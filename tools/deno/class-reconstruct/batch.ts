import { exists } from "@std/fs";
import { dirname, join, relative } from "@std/path";
import { runWithSlots } from "../lib/concurrency.ts";
import type { GameIdentity, ScriptingBackend } from "../lib/config.ts";
import {
  createOpenCodeBatchWorkspace,
  createProviderAbortController,
  emptyWorkerSummary,
  extractBearerSecret,
  makeBatchId,
  prepareOpenCodeBatch,
  type ProviderAbortHandle,
  toWorkerSummary,
  type WorkerSummary,
  writeWorkerLogs,
} from "../lib/opencode/batch.ts";
import {
  type AgentFiles,
  loadAgentFiles,
  type ProvidersMap,
  redactSecrets,
  renderTemplate,
} from "../lib/opencode/config.ts";
import {
  type OpenCodeServerHandle,
  runWorkerSafe,
  startOpenCodeServer,
  type WorkerOutcome,
} from "../lib/opencode/process.ts";
import { copyFileNew, createExclusiveDir, sanitizeName, writeNewText } from "../lib/paths.ts";
import type { ReconstructLogger } from "../lib/reconstruct/backend.ts";
import type { CheckReport } from "../lib/reconstruct/checker.ts";
import type { GameLayout } from "../lib/reconstruct/config.ts";
import { createCSharpReference } from "../lib/reconstruct/csharp.ts";
import { emptyHexRaysHelpers, type HexRaysHelpers } from "../lib/reconstruct/hexrays.ts";
import type { TaskNote } from "../lib/reconstruct/mcp_tools.ts";
import { type ReconstructionSlotHandle, startReconstructionServer } from "../lib/reconstruct/server.ts";
import { parseFullType, splitTypeCandidates } from "../lib/reconstruct/types.ts";
import { buildReconstructServerConfig, reconstructSlotAgentName, type ReconstructSlotConfigSpec } from "./agent.ts";
import { defaultStepBudget, resolveTaskSteps, type StepBudgetConfig } from "./config.ts";

export type TaskStatus = "passed" | "check-failed" | "infra-failed" | "not-run";
export type BatchStatus = "passed" | "failed" | "aborted";

type ServerTask = Awaited<ReturnType<typeof startReconstructionServer>>["tasks"][number];

export interface BatchOptions {
  game: GameIdentity;
  assembly?: string;
  types: string[];
  concurrency: number;
  model: string;
  steps: number | null;
  stepBudget?: StepBudgetConfig;
  maxStalledChecks?: number;
  timeoutMinutes: number;
  opencode: string;
  output: string;
  tempRoot: string;
  workRoot?: string;
  idaUrl?: string | null;
  managedDir?: string | null;
  agentDir?: string;
  agent?: AgentFiles;
  providers: ProvidersMap;
  env: Record<string, string>;
  hostEnv: Record<string, string>;
  layout: GameLayout;
  hexraysHelpers?: HexRaysHelpers;
  signal?: AbortSignal;
  logger?: ReconstructLogger;
}

interface ResolvedSource {
  fullType: string;
  namespace: string;
  name: string;
  sourcePath: string;
  sourceRelative: string;
  sourceBytes: number;
}

interface PreparedTask {
  index: number;
  source: ResolvedSource;
  name: string;
  stepBudget: number;
  outputDir: string;
}

type ReconstructSlotRuntime = ReconstructSlotConfigSpec & {
  clientRuntimeDir: string;
  mcpSlot: ReconstructionSlotHandle;
};

export interface TaskResult {
  index: number;
  fullType: string;
  directory: string;
  source: string;
  status: TaskStatus;
  durationMs: number;
  stepBudget?: number;
  error?: string;
  worker: WorkerSummary;
  check?: {
    passed: boolean;
    artifacts: number;
    compileErrors: number;
    contractMismatches: number;
    semanticMismatches: number;
    semanticWarnings: number;
    nativeCoverage: CheckReport["nativeCoverage"];
  };
  notes?: TaskNote[];
  files?: {
    candidate: string | null;
    check: string | null;
    checkError: string | null;
    nativeFacts: string | null;
    notes: string | null;
    stdout: string | null;
    stderr: string | null;
  };
}

export interface BatchSummary {
  schemaVersion: 1;
  scriptingBackend: ScriptingBackend;
  batchId: string;
  assembly: string;
  batchDirectory: string;
  status: BatchStatus;
  startedAt: string;
  finishedAt: string;
  model: string;
  agent: string;
  concurrency: number;
  steps: number | null;
  stepBudget: StepBudgetConfig;
  maxStalledChecks: number;
  idaUrl: string | null;
  aborted: boolean;
  counts: {
    passed: number;
    checkFailed: number;
    infraFailed: number;
    notRun: number;
  };
  tasks: TaskResult[];
}

export async function runBatch(options: BatchOptions): Promise<BatchSummary> {
  const assembly = options.assembly?.trim() || "Assembly-CSharp";
  if (options.types.length === 0) throw new Error(`Provide at least one fully-qualified ${assembly} type`);
  if (new Set(options.types).size !== options.types.length) throw new Error("Types must be unique");

  const agent = options.agent ?? (options.agentDir ? await loadAgentFiles(options.agentDir) : undefined);
  if (!agent) throw new Error("BatchOptions requires agent or agentDir");

  const { credentials, secrets } = await prepareOpenCodeBatch({
    opencode: options.opencode,
    model: options.model,
    providers: options.providers,
    env: options.env,
    hostEnv: options.hostEnv,
  });

  const sourceRoot = await Deno.realPath(options.layout.sourceRoot);
  const layout: GameLayout = { ...options.layout, sourceRoot };
  const hexraysHelpers: HexRaysHelpers = options.hexraysHelpers ?? {
    ...emptyHexRaysHelpers,
    gcWriteBarrierGlobals: [],
  };
  const sources = await resolveTypeSources(layout, options.types);

  const startedAt = new Date().toISOString();
  const batchId = makeBatchId(startedAt);
  const slotCount = Math.min(options.concurrency, sources.length);
  const padWidth = Math.max(2, String(sources.length).length);
  const taskSpecs = sources.map((source, index) => ({
    index,
    source,
    name: `${String(index + 1).padStart(padWidth, "0")}-${sanitizeName(source.fullType)}`,
    stepBudget: resolveTaskSteps(source.sourceBytes, options.steps, options.stepBudget),
  }));
  const distinctBudgets = [...new Set(taskSpecs.map((t) => t.stepBudget))].sort((a, b) => a - b);
  const singleBudget = distinctBudgets.length === 1;

  await using workspace = await createOpenCodeBatchWorkspace({
    tempRoot: options.tempRoot,
    prefix: "class-reconstruct-",
    slotCount,
    onCleanupError: (error, privateRoot) => {
      options.logger?.info(`Could not remove private batch directory ${privateRoot}: ${String(error)}`);
    },
  });

  await Promise.all(
    workspace.slots.map((slotDirs) => writeNewText(join(slotDirs.slotDir, "Candidate.cs"), "")),
  );

  options.logger?.info(`Starting reconstruction server for ${taskSpecs.length} task(s) in ${assembly}...`);
  const effectiveLayout: GameLayout = options.managedDir !== undefined
    ? { ...layout, managedDir: options.managedDir }
    : layout;
  await using server = await startReconstructionServer({
    layout: effectiveLayout,
    assembly,
    idaUrl: options.idaUrl ?? null,
    hexraysHelpers,
    workspaceRoot: workspace.serverWorkDir,
    workRoot: options.workRoot ?? workspace.privateRoot,
    tasks: taskSpecs.map(({ source }) => ({ fullType: source.fullType })),
    slots: workspace.slots.map((slotDirs) => ({
      directory: slotDirs.slotName,
      mcpServerName: `reconstruct_${slotDirs.index}`,
    })),
    signal: options.signal,
    maxStalledChecks: options.maxStalledChecks ?? 0,
    logger: options.logger,
  });
  assertServerTaskOrder(server.tasks, taskSpecs);

  const slots: ReconstructSlotRuntime[] = server.slots.map((mcpSlot) => {
    const slotDirs = workspace.slots[mcpSlot.index];
    return {
      index: mcpSlot.index,
      mcpServerName: `reconstruct_${mcpSlot.index}`,
      candidateRelPath: `${slotDirs.slotName}/Candidate.cs`,
      candidatePath: mcpSlot.sourcePath,
      previousOverrideRelPath: `${slotDirs.slotName}/PreviousOverride.cs`,
      previousOverridePath: join(slotDirs.slotDir, "PreviousOverride.cs"),
      clientRuntimeDir: slotDirs.clientRuntimeDir,
      connection: mcpSlot.connection,
      mcpSlot,
    };
  });

  const serverConfig = buildReconstructServerConfig({
    agent: agent.agent,
    game: options.game,
    assembly,
    providers: options.providers,
    model: options.model,
    stepBudgets: distinctBudgets,
    referenceRoot: layout.sourceRoot,
    slots,
  });

  const allSecrets = [
    ...secrets,
    ...slots.map((s) => extractBearerSecret(s.connection)),
  ];

  options.logger?.info(`Starting shared OpenCode server for ${slotCount} slot(s)...`);
  await using openCodeServer = await startOpenCodeServer({
    opencode: options.opencode,
    workDir: workspace.serverWorkDir,
    runtimeDir: workspace.serverRuntimeDir,
    config: serverConfig,
    credentials,
    hostEnv: options.hostEnv,
    secrets: allSecrets,
    signal: options.signal,
    onUnexpectedExit: (code, logs) => {
      options.logger?.warn(`Shared OpenCode server exited unexpectedly with status ${code}: ${logs}`);
    },
  });

  const batchDirectory = await createExclusiveDir(options.output, batchId);
  options.logger?.info(`Batch: ${batchDirectory}`);
  const prepared: PreparedTask[] = [];
  for (const spec of taskSpecs) {
    const outputDir = await createExclusiveDir(batchDirectory, spec.name);
    prepared.push({ ...spec, outputDir });
  }

  options.logger?.info(`Starting ${prepared.length} task(s) across ${slotCount} slot(s)`);
  const providerAbort = createProviderAbortController(options.signal, (reason) => {
    options.logger?.warn(`Aborting remaining batch tasks: ${reason}`);
  });
  const results = await runTasks({
    options,
    agent,
    openCodeServer,
    serverWorkDir: workspace.serverWorkDir,
    privateRoot: workspace.privateRoot,
    allSecrets,
    singleBudget,
    prepared,
    slots,
    serverTasks: server.tasks,
    providerAbort,
  });
  return await writeSummary(
    options,
    agent.agent.name,
    batchDirectory,
    batchId,
    startedAt,
    results,
    providerAbort.abortedByProvider,
  );
}

async function resolveTypeSources(
  layout: {
    repoRoot: string;
    sourceRoot: string;
  },
  types: string[],
): Promise<ResolvedSource[]> {
  const csharp = createCSharpReference(layout.sourceRoot);
  const resolved: ResolvedSource[] = [];
  for (const fullType of types) {
    parseFullType(fullType);
    let matchedNs = "";
    let matchedName = fullType;
    let sourcePath: string | null = null;
    for (const { namespace, name } of splitTypeCandidates(fullType)) {
      const candidate = await csharp.findTypeSource(namespace, name);
      if (candidate) {
        matchedNs = namespace;
        matchedName = name;
        sourcePath = candidate;
        break;
      }
    }
    if (!sourcePath) {
      throw new Error(`No decompiled source for '${fullType}' under ${layout.sourceRoot}`);
    }
    const sourceBytes = (await Deno.stat(sourcePath)).size;
    resolved.push({
      fullType,
      namespace: matchedNs,
      name: matchedName,
      sourcePath,
      sourceRelative: relative(layout.repoRoot, sourcePath),
      sourceBytes,
    });
  }
  return resolved;
}

function assertServerTaskOrder(
  serverTasks: ServerTask[],
  staged: Pick<PreparedTask, "source">[],
): void {
  if (serverTasks.length !== staged.length) {
    throw new Error(`Reconstruction server returned ${serverTasks.length} tasks for ${staged.length} candidates`);
  }
  for (const [index, task] of staged.entries()) {
    if (serverTasks[index].fullType !== task.source.fullType) {
      throw new Error(`Reconstruction server task order changed at index ${index}`);
    }
  }
}

async function runTasks(context: {
  options: BatchOptions;
  agent: AgentFiles;
  openCodeServer: OpenCodeServerHandle;
  serverWorkDir: string;
  privateRoot: string;
  allSecrets: string[];
  singleBudget: boolean;
  prepared: PreparedTask[];
  slots: ReconstructSlotRuntime[];
  serverTasks: ServerTask[];
  providerAbort: ProviderAbortHandle;
}): Promise<TaskResult[]> {
  const { options, prepared, slots, serverTasks, providerAbort } = context;
  const results: TaskResult[] = [];
  await runWithSlots(slots.length, prepared, async (task, slotIndex) => {
    if (providerAbort.signal.aborted) {
      results[task.index] = notRunResult(task, providerAbort.reason);
      return;
    }
    const slot = slots[slotIndex];
    const serverTask = serverTasks[task.index];
    options.logger?.info(
      `[${task.index + 1}/${prepared.length}] ${task.source.fullType}: started (budget=${task.stepBudget} steps)`,
    );
    const result = await runTask(context, task, slot, serverTask);
    options.logger?.info(
      `[${task.index + 1}/${prepared.length}] ${task.source.fullType}: ${result.status} ` +
        `(${(result.durationMs / 1000).toFixed(1)}s)`,
    );
    results[task.index] = result;
  });
  return results;
}

function notRunResult(task: PreparedTask, reason?: string): TaskResult {
  return {
    index: task.index,
    fullType: task.source.fullType,
    directory: task.name,
    source: task.source.sourceRelative,
    status: "not-run",
    durationMs: 0,
    worker: emptyWorkerSummary({
      aborted: true,
      error: reason ?? "Batch was stopped before this task started",
    }),
  };
}

export function resolveStaleOverridePath(
  repoRoot: string,
  sourceRoot: string,
  assembly: string,
  sourcePath: string,
  reconstructedRoot?: string | null,
): string {
  const sourceWithinAssembly = relative(sourceRoot, sourcePath);
  const staleBase = reconstructedRoot
    ? join(dirname(reconstructedRoot.replace(/[\\/]+$/, "")), "stale")
    : join(repoRoot, "extracted", "reconstructed-cs", "stale");
  return join(staleBase, assembly, sourceWithinAssembly);
}

async function runTask(
  context: {
    options: BatchOptions;
    agent: AgentFiles;
    openCodeServer: OpenCodeServerHandle;
    serverWorkDir: string;
    privateRoot: string;
    allSecrets: string[];
    singleBudget: boolean;
    providerAbort: ProviderAbortHandle;
  },
  task: PreparedTask,
  slot: ReconstructSlotRuntime,
  serverTask: ServerTask,
): Promise<TaskResult> {
  const {
    options,
    agent,
    openCodeServer,
    serverWorkDir,
    privateRoot,
    allSecrets,
    singleBudget,
    providerAbort,
  } = context;
  const start = performance.now();
  const secrets = [...allSecrets, openCodeServer.password];

  await Deno.copyFile(task.source.sourcePath, slot.candidatePath);
  const assembly = options.assembly ?? "Assembly-CSharp";
  const staleOverridePath = resolveStaleOverridePath(
    options.layout.repoRoot,
    options.layout.sourceRoot,
    assembly,
    task.source.sourcePath,
    options.layout.reconstructedRoot,
  );
  let previousOverrideFile: string | null = null;
  if (slot.previousOverridePath && slot.previousOverrideRelPath && await exists(staleOverridePath)) {
    await Deno.copyFile(staleOverridePath, slot.previousOverridePath);
    previousOverrideFile = slot.previousOverrideRelPath;
    options.logger?.info(
      `[#${task.index + 1}] ${task.source.fullType}: staged delta reference from ${
        relative(options.layout.repoRoot, staleOverridePath)
      }`,
    );
  } else if (slot.previousOverridePath) {
    await Deno.remove(slot.previousOverridePath).catch((error) => {
      if (!(error instanceof Deno.errors.NotFound)) throw error;
    });
  }
  slot.mcpSlot.bindTask(task.index);

  const agentName = reconstructSlotAgentName(agent.agent.name, slot.index, task.stepBudget, singleBudget);
  const prompt = renderTemplate(agent.prompt, {
    fullType: task.source.fullType,
    candidateFile: slot.candidateRelPath,
    mcpPrefix: slot.mcpServerName,
    previousOverrideFile,
  });
  const title = `reconstruct-${task.name}-${crypto.randomUUID().slice(0, 8)}`;

  const stallAbort = new AbortController();
  let stalledReason: string | undefined;
  serverTask.onStall((reason) => {
    stalledReason = reason;
    stallAbort.abort(reason);
  });
  const taskSignal = AbortSignal.any([stallAbort.signal, providerAbort.signal]);

  try {
    const worker = await runWorkerSafe({
      opencode: options.opencode,
      agentName,
      model: options.model,
      workDir: serverWorkDir,
      runtimeDir: slot.clientRuntimeDir,
      server: openCodeServer,
      prompt,
      title,
      timeoutMs: options.timeoutMinutes * 60_000,
      hostEnv: options.hostEnv,
      secrets: allSecrets,
      signal: taskSignal,
      onFatalProviderError: providerAbort.onFatalProviderError,
    });

    const batchAborted = providerAbort.signal.aborted;
    const stalled = Boolean(stalledReason) && !batchAborted;
    const outputs = await writeWorkerLogs(task.outputDir, worker);
    const candidate = await persistCandidate(privateRoot, slot.candidatePath, task.outputDir);
    const notes = await persistNotes(serverTask.notesPath, task.outputDir, secrets);
    const shouldCheck = worker.started && !batchAborted && !worker.fatalProviderError && (!worker.aborted || stalled);
    const check = shouldCheck
      ? await runFinalCheck(serverTask, task.outputDir, secrets)
      : { nativeFacts: false, checkFile: false, checkErrorFile: false };
    const status = classify(worker, check, outputs.error, candidate.error, stalled, batchAborted);
    const errors = [stalledReason, outputs.error, candidate.error, notes.error, check.error].filter(
      (error): error is string => Boolean(error),
    );

    return {
      index: task.index,
      fullType: task.source.fullType,
      directory: task.name,
      source: task.source.sourceRelative,
      status,
      durationMs: Math.round(performance.now() - start),
      stepBudget: task.stepBudget,
      ...(errors.length > 0 ? { error: redactSecrets(errors.join("; "), secrets) } : {}),
      worker: toWorkerSummary(worker, { stalled }),
      ...(check.report ? { check: summarizeCheck(check.report) } : {}),
      ...(notes.items.length > 0 ? { notes: notes.items } : {}),
      files: {
        candidate: candidate.written ? "Candidate.cs" : null,
        check: check.checkFile ? "check.json" : null,
        checkError: check.checkErrorFile ? "check-error.json" : null,
        nativeFacts: check.nativeFacts ? "native-facts.json" : null,
        notes: notes.written ? "notes.jsonl" : null,
        stdout: outputs.stdoutWritten ? "stdout.jsonl" : null,
        stderr: outputs.stderrWritten ? "stderr.log" : null,
      },
    };
  } finally {
    slot.mcpSlot.unbindTask();
  }
}

function classify(
  worker: WorkerOutcome,
  check: { report?: CheckReport; error?: string },
  outputError: string | undefined,
  candidateError: string | undefined,
  stalled = false,
  batchAborted = false,
): TaskStatus {
  if (outputError || candidateError || check.error) return "infra-failed";
  if (!worker.started || worker.timedOut || worker.fatalProviderError) return "infra-failed";
  if (stalled) return check.report?.passed ? "passed" : "check-failed";
  if (worker.aborted || batchAborted || worker.exitCode !== 0) return "infra-failed";
  if (check.report?.passed) return "passed";
  return "check-failed";
}

async function persistCandidate(
  privateRoot: string,
  candidatePath: string,
  outputDir: string,
): Promise<{ written: boolean; error?: string }> {
  try {
    await copyFileNew(candidatePath, join(outputDir, "Candidate.cs"), privateRoot);
    return { written: true };
  } catch (error) {
    return { written: false, error: String(error) };
  }
}

async function persistNotes(
  notesPath: string,
  outputDir: string,
  secrets: string[],
): Promise<{ items: TaskNote[]; written: boolean; error?: string }> {
  let raw: string;
  try {
    raw = await Deno.readTextFile(notesPath);
  } catch (error) {
    if (error instanceof Deno.errors.NotFound) return { items: [], written: false };
    return { items: [], written: false, error: redactSecrets(String(error), secrets) };
  }
  const redacted = redactSecrets(raw, secrets);
  const items: TaskNote[] = [];
  for (const line of redacted.split(/\r?\n/)) {
    if (line.trim() === "") continue;
    try {
      items.push(JSON.parse(line) as TaskNote);
    } catch {
      // Ignore malformed note lines while still preserving raw notes.jsonl.
    }
  }
  try {
    await writeNewText(join(outputDir, "notes.jsonl"), redacted);
    return { items, written: true };
  } catch (error) {
    return { items, written: false, error: redactSecrets(`Could not write notes.jsonl: ${String(error)}`, secrets) };
  }
}

async function runFinalCheck(
  serverTask: ServerTask,
  outputDir: string,
  secrets: string[],
): Promise<{
  report?: CheckReport;
  error?: string;
  nativeFacts: boolean;
  checkFile: boolean;
  checkErrorFile: boolean;
}> {
  let report: CheckReport | undefined;
  let error: string | undefined;
  let checkFile = false;
  let checkErrorFile = false;
  try {
    report = await serverTask.check();
    try {
      await writeNewText(join(outputDir, "check.json"), redactSecrets(JSON.stringify(report, null, 2) + "\n", secrets));
      checkFile = true;
    } catch (writeError) {
      error = redactSecrets(`Could not write check.json: ${String(writeError)}`, secrets);
    }
  } catch (caught) {
    error = redactSecrets(String(caught), secrets);
    try {
      await writeNewText(join(outputDir, "check-error.json"), JSON.stringify({ error }, null, 2) + "\n");
      checkErrorFile = true;
    } catch (writeError) {
      error = redactSecrets(`${error}; could not write check-error.json: ${String(writeError)}`, secrets);
    }
  }

  let nativeFacts = false;
  if (serverTask.nativeFactsPath !== null) {
    try {
      await copyFileNew(serverTask.nativeFactsPath, join(outputDir, "native-facts.json"));
      nativeFacts = true;
    } catch (caught) {
      if (!(caught instanceof Deno.errors.NotFound)) {
        const copyError = redactSecrets(String(caught), secrets);
        error = error ? `${error}; ${copyError}` : copyError;
      }
    }
  }
  return { ...(report ? { report } : {}), ...(error ? { error } : {}), nativeFacts, checkFile, checkErrorFile };
}

function summarizeCheck(report: CheckReport): NonNullable<TaskResult["check"]> {
  return {
    passed: report.passed,
    artifacts: report.artifacts.length,
    compileErrors: report.compileErrors.length,
    contractMismatches: report.contractMismatches.length,
    semanticMismatches: report.semanticMismatches.length,
    semanticWarnings: report.semanticWarnings.length,
    nativeCoverage: report.nativeCoverage,
  };
}

async function writeSummary(
  options: BatchOptions,
  agentName: string,
  batchDirectory: string,
  batchId: string,
  startedAt: string,
  tasks: TaskResult[],
  providerAborted = false,
): Promise<BatchSummary> {
  const counts = { passed: 0, checkFailed: 0, infraFailed: 0, notRun: 0 };
  for (const task of tasks) {
    if (task.status === "passed") counts.passed++;
    else if (task.status === "check-failed") counts.checkFailed++;
    else if (task.status === "infra-failed") counts.infraFailed++;
    else counts.notRun++;
  }
  const aborted = Boolean(options.signal?.aborted) || providerAborted;
  const summary: BatchSummary = {
    schemaVersion: 1,
    scriptingBackend: options.game.scriptingBackend,
    batchId,
    assembly: options.assembly?.trim() || "Assembly-CSharp",
    batchDirectory,
    status: aborted ? "aborted" : counts.passed === tasks.length ? "passed" : "failed",
    startedAt,
    finishedAt: new Date().toISOString(),
    model: options.model,
    agent: agentName,
    concurrency: options.concurrency,
    steps: options.steps,
    stepBudget: options.stepBudget ?? defaultStepBudget,
    maxStalledChecks: options.maxStalledChecks ?? 0,
    idaUrl: options.idaUrl ?? null,
    aborted,
    counts,
    tasks,
  };
  await writeNewText(join(batchDirectory, "summary.json"), JSON.stringify(summary, null, 2) + "\n");
  options.logger?.info(
    `Summary: passed=${summary.counts.passed} check-failed=${summary.counts.checkFailed} ` +
      `infra-failed=${summary.counts.infraFailed} not-run=${summary.counts.notRun}`,
  );
  return summary;
}
