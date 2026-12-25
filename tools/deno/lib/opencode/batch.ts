import { join } from "@std/path";
import type { McpConnection } from "../mcp.ts";
import { createExclusiveDir, removeIfExists, writeNewText, writeTextAtomic } from "../paths.ts";
import {
  assertOpenCodeBinary,
  parseModelRef,
  type ProviderConfig,
  type ProvidersMap,
  resolveProviderCredentials,
  validateModelSelection,
} from "./config.ts";
import { emptyMetrics, type WorkerMetrics, type WorkerOutcome } from "./process.ts";

export interface WorkerSummary {
  started: boolean;
  exitCode: number | null;
  timedOut: boolean;
  aborted: boolean;
  stalled?: boolean;
  error?: string;
  steps: number;
  toolCalls: number;
  tokens: WorkerMetrics["tokens"];
  cost: number;
  eventErrors?: string[];
}

export interface BatchSlotDirs {
  index: number;
  slotName: string;
  slotDir: string;
  clientRuntimeDir: string;
}

export interface OpenCodeBatchWorkspace {
  privateRoot: string;
  serverWorkDir: string;
  serverRuntimeDir: string;
  slots: BatchSlotDirs[];
  close: () => Promise<void>;
  [Symbol.asyncDispose]: () => Promise<void>;
}

export interface ProviderAbortHandle {
  readonly signal: AbortSignal;
  readonly providerSignal: AbortSignal;
  readonly reason: string | undefined;
  readonly abortedByProvider: boolean;
  onFatalProviderError: (reason: string) => void;
}

export interface IncrementalSummaryWriter<TSummary> {
  writeIntermediate(buildSnapshot: () => TSummary): Promise<void>;
  writeFinal(buildSnapshot: () => TSummary): Promise<TSummary>;
}

export function createIncrementalSummaryWriter<TSummary>(
  summaryPath: string,
  logger?: { warn(message: string): unknown },
): IncrementalSummaryWriter<TSummary> {
  let writeChain: Promise<void> = Promise.resolve();

  const enqueueWrite = (buildSnapshot: () => TSummary): Promise<TSummary> => {
    const snapshot = buildSnapshot();
    const payload = JSON.stringify(snapshot, null, 2) + "\n";
    const writeOp = writeChain.then(() => writeTextAtomic(summaryPath, payload));
    writeChain = writeOp.catch(() => {});
    return writeOp.then(() => snapshot);
  };

  return {
    async writeIntermediate(buildSnapshot: () => TSummary): Promise<void> {
      try {
        await enqueueWrite(buildSnapshot);
      } catch (error) {
        const message = `Failed to write intermediate summary.json: ${String(error)}`;
        if (logger) logger.warn(message);
        else console.error(message);
      }
    },
    writeFinal(buildSnapshot: () => TSummary): Promise<TSummary> {
      return enqueueWrite(buildSnapshot);
    },
  };
}

export function makeBatchId(startedAt = new Date().toISOString()): string {
  return `${startedAt.replaceAll(":", "-").replaceAll(".", "-")}-${crypto.randomUUID().slice(0, 8)}`;
}

export async function prepareOpenCodeBatch(options: {
  opencode: string;
  model: string;
  providers: ProvidersMap;
  env: Record<string, string>;
  hostEnv: Record<string, string>;
}): Promise<{
  provider: ProviderConfig;
  credentials: Record<string, string>;
  secrets: string[];
}> {
  const selection = parseModelRef(options.model);
  const provider = validateModelSelection(options.providers, selection);
  const credentials = resolveProviderCredentials(provider, options.env, options.hostEnv);
  await assertOpenCodeBinary(options.opencode);
  return { provider, credentials, secrets: Object.values(credentials) };
}

export function createProviderAbortController(
  baseSignal: AbortSignal | undefined,
  onAbort?: (reason: string) => void,
): ProviderAbortHandle {
  const controller = new AbortController();
  const combinedSignal = baseSignal ? AbortSignal.any([baseSignal, controller.signal]) : controller.signal;
  let abortReason: string | undefined;

  return {
    get signal() {
      return combinedSignal;
    },
    get providerSignal() {
      return controller.signal;
    },
    get reason() {
      return abortReason;
    },
    get abortedByProvider() {
      return controller.signal.aborted;
    },
    onFatalProviderError(reason: string) {
      if (controller.signal.aborted) return;
      abortReason = reason;
      onAbort?.(reason);
      controller.abort(reason);
    },
  };
}

export function extractBearerSecret(connection: McpConnection): string {
  return (connection.headers.Authorization ?? "").replace(/^Bearer\s+/i, "");
}

export function toWorkerSummary(
  outcome: WorkerOutcome,
  options: { stalled?: boolean } = {},
): WorkerSummary {
  const eventErrors = outcome.metrics.errors;
  return {
    started: outcome.started,
    exitCode: outcome.exitCode,
    timedOut: outcome.timedOut,
    aborted: outcome.aborted,
    ...(options.stalled ? { stalled: true } : {}),
    ...(outcome.error ? { error: outcome.error } : {}),
    steps: outcome.metrics.steps,
    toolCalls: outcome.metrics.toolCalls,
    tokens: outcome.metrics.tokens,
    cost: outcome.metrics.cost,
    ...(eventErrors.length > 0 ? { eventErrors } : {}),
  };
}

export function emptyWorkerSummary(options: { aborted?: boolean; error?: string } = {}): WorkerSummary {
  const m = emptyMetrics();
  return {
    started: false,
    exitCode: null,
    timedOut: false,
    aborted: options.aborted ?? false,
    ...(options.error ? { error: options.error } : {}),
    steps: m.steps,
    toolCalls: m.toolCalls,
    tokens: m.tokens,
    cost: m.cost,
  };
}

export async function writeWorkerLogs(
  outputDir: string,
  outcome: Pick<WorkerOutcome, "stdout" | "stderr">,
): Promise<{ stdoutWritten: boolean; stderrWritten: boolean; error?: string }> {
  const errors: string[] = [];
  let stdoutWritten = false;
  let stderrWritten = false;
  try {
    await writeNewText(join(outputDir, "stdout.jsonl"), outcome.stdout);
    stdoutWritten = true;
  } catch (error) {
    errors.push(String(error));
  }
  try {
    await writeNewText(join(outputDir, "stderr.log"), outcome.stderr);
    stderrWritten = true;
  } catch (error) {
    errors.push(String(error));
  }
  return { stdoutWritten, stderrWritten, ...(errors.length > 0 ? { error: errors.join("; ") } : {}) };
}

export async function createOpenCodeBatchWorkspace(options: {
  tempRoot: string;
  prefix: string;
  slotCount: number;
  onCleanupError?: (error: unknown, privateRoot: string) => void;
}): Promise<OpenCodeBatchWorkspace> {
  await Deno.mkdir(options.tempRoot, { recursive: true });
  const privateRoot = await Deno.realPath(
    await Deno.makeTempDir({ dir: options.tempRoot, prefix: options.prefix }),
  );
  let closed = false;
  const close = async (): Promise<void> => {
    if (closed) return;
    closed = true;
    try {
      await removeIfExists(privateRoot, { recursive: true });
    } catch (error) {
      options.onCleanupError?.(error, privateRoot);
    }
  };

  try {
    const serverWorkDir = await createExclusiveDir(privateRoot, "work");
    const serverRuntimeDir = await createExclusiveDir(privateRoot, "server-runtime");
    const slots: BatchSlotDirs[] = await Promise.all(
      Array.from({ length: options.slotCount }, async (_, index) => {
        const slotName = `slot-${index}`;
        const slotDir = await createExclusiveDir(serverWorkDir, slotName);
        const clientRuntimeDir = await createExclusiveDir(privateRoot, `${slotName}-runtime`);
        return { index, slotName, slotDir, clientRuntimeDir };
      }),
    );

    return {
      privateRoot,
      serverWorkDir,
      serverRuntimeDir,
      slots,
      close,
      [Symbol.asyncDispose]: close,
    };
  } catch (error) {
    await close();
    throw error;
  }
}
