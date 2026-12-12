import { join } from "@std/path";
import { emptyMetrics, type McpConnection, redactSecrets, type WorkerMetrics, type WorkerOutcome } from "./opencode.ts";
import { createExclusiveDir, writeNewText } from "./paths.ts";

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

export function extractBearerSecret(connection: McpConnection): string {
  return (connection.headers.Authorization ?? "").replace(/^Bearer\s+/i, "");
}

export function toWorkerSummary(
  outcome: WorkerOutcome,
  options: { stalled?: boolean; secrets?: Iterable<string> } = {},
): WorkerSummary {
  const eventErrors = options.secrets
    ? outcome.metrics.errors.map((entry) => redactSecrets(entry, options.secrets!))
    : outcome.metrics.errors;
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
      await Deno.remove(privateRoot, { recursive: true });
    } catch (error) {
      if (!(error instanceof Deno.errors.NotFound)) {
        options.onCleanupError?.(error, privateRoot);
      }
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
