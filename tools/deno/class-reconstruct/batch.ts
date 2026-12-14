import { join, relative } from "@std/path";
import { DatabaseSync } from "node:sqlite";
import { runWithSlots } from "../lib/concurrency.ts";
import type { GameIdentity, ScriptingBackend } from "../lib/config.ts";
import {
  type AgentFiles,
  emptyMetrics,
  loadAgentFiles,
  makeBatchId,
  type OpenCodeServerHandle,
  prepareOpenCodeBatch,
  type ProvidersMap,
  redactSecrets,
  renderTemplate,
  runWorker,
  startOpenCodeServer,
} from "../lib/opencode.ts";
import {
  createOpenCodeBatchWorkspace,
  emptyWorkerSummary,
  extractBearerSecret,
  toWorkerSummary,
  type WorkerSummary,
  writeWorkerLogs,
} from "../lib/opencode_batch.ts";
import { assertFileExists, copyFileNew, createExclusiveDir, sanitizeName, writeNewText } from "../lib/paths.ts";
import { parseFullType } from "../lib/reconstruction.ts";
import type { CheckReport } from "../mcp-reconstruct/checker.ts";
import type { GameLayout } from "../mcp-reconstruct/config.ts";
import { createCSharpReference } from "../mcp-reconstruct/csharp.ts";
import { emptyHexRaysHelpers, type HexRaysHelpers } from "../mcp-reconstruct/hexrays.ts";
import { resolveAssemblyType } from "../mcp-reconstruct/il2cpp.ts";
import type { TaskNote } from "../mcp-reconstruct/mcp_tools.ts";
import { type ReconstructionSlotHandle, startReconstructionServer } from "../mcp-reconstruct/server.ts";
import { buildReconstructServerConfig, reconstructSlotAgentName, type ReconstructSlotConfigSpec } from "./agent.ts";
import { defaultStepBudget, resolveTaskSteps, type StepBudgetConfig } from "./config.ts";

export type TaskStatus = "passed" | "check-failed" | "infra-failed" | "not-run";
export type BatchStatus = "passed" | "failed" | "aborted";

type ServerTask = Awaited<ReturnType<typeof startReconstructionServer>>["tasks"][number];

export interface BatchOptions {
  game: GameIdentity;
  assembly?: string;
  decompiledRoot?: string;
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
  idaUrl?: string | null;
  managedDir?: string | null;
  checkerDll: string;
  agentDir?: string;
  agent?: AgentFiles;
  providers: ProvidersMap;
  env: Record<string, string>;
  hostEnv: Record<string, string>;
  layout: GameLayout;
  hexraysHelpers?: HexRaysHelpers;
  signal?: AbortSignal;
  progress?: (message: string) => void;
  warn?: (message: string) => void;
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

  await assertFileExists(options.checkerDll);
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
  const sources = await resolveTypeSources(layout, options.types, assembly);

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
      options.progress?.(`Could not remove private batch directory ${privateRoot}: ${String(error)}`);
    },
  });

  await Promise.all(
    workspace.slots.map((slotDirs) => writeNewText(join(slotDirs.slotDir, "Candidate.cs"), "")),
  );

  options.progress?.(`Starting reconstruction server for ${taskSpecs.length} task(s) in ${assembly}...`);
  await using server = await startReconstructionServer({
    preloaded: {
      layout,
      hexraysHelpers,
    },
    inline: {
      ...(options.idaUrl !== undefined ? { idaUrl: options.idaUrl } : {}),
      ...(options.managedDir !== undefined ? { managedDir: options.managedDir } : {}),
      assembly,
      sourceRoot,
      checkerDll: options.checkerDll,
      workspaceRoot: workspace.serverWorkDir,
      tasks: taskSpecs.map(({ source }) => ({ fullType: source.fullType })),
      slots: workspace.slots.map((slotDirs) => ({
        directory: slotDirs.slotName,
        mcpServerName: `reconstruct_${slotDirs.index}`,
      })),
    },
    signal: options.signal,
    maxStalledChecks: options.maxStalledChecks ?? 0,
    log: (level, message) => {
      if (level === "warn") (options.warn ?? options.progress)?.(message);
      else options.progress?.(message);
    },
  });
  assertServerTaskOrder(server.tasks, taskSpecs);

  const slots: ReconstructSlotRuntime[] = server.slots.map((mcpSlot) => {
    const slotDirs = workspace.slots[mcpSlot.index];
    return {
      index: mcpSlot.index,
      mcpServerName: `reconstruct_${mcpSlot.index}`,
      candidateRelPath: `${slotDirs.slotName}/Candidate.cs`,
      candidatePath: mcpSlot.sourcePath,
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
  ].filter((secret) => secret.length >= 6);

  options.progress?.(`Starting shared OpenCode server for ${slotCount} slot(s)...`);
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
      (options.warn ?? options.progress)?.(`Shared OpenCode server exited unexpectedly with status ${code}: ${logs}`);
    },
  });

  const batchDirectory = await createExclusiveDir(options.output, batchId);
  options.progress?.(`Batch: ${batchDirectory}`);
  const prepared: PreparedTask[] = [];
  for (const spec of taskSpecs) {
    const outputDir = await createExclusiveDir(batchDirectory, spec.name);
    prepared.push({ ...spec, outputDir });
  }

  options.progress?.(`Starting ${prepared.length} task(s) across ${slotCount} slot(s)`);
  const providerAbort = new AbortController();
  let providerAbortReason: string | undefined;
  const onFatalProviderError = (reason: string) => {
    if (providerAbort.signal.aborted) return;
    providerAbortReason = reason;
    (options.warn ?? options.progress)?.(`Aborting remaining batch tasks: ${reason}`);
    providerAbort.abort(reason);
  };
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
    providerAbortSignal: providerAbort.signal,
    getProviderAbortReason: () => providerAbortReason,
    onFatalProviderError,
  });
  return await writeSummary(
    options,
    agent.agent.name,
    batchDirectory,
    batchId,
    startedAt,
    results,
    Boolean(providerAbortReason),
  );
}

async function resolveTypeSources(
  layout: {
    repoRoot: string;
    sourceRoot: string;
    scriptingBackend: ScriptingBackend;
    il2cppDatabase: string | null;
  },
  types: string[],
  assembly: string,
): Promise<ResolvedSource[]> {
  const image = `${assembly}.dll`;
  const csharp = createCSharpReference(layout.sourceRoot);
  if (layout.scriptingBackend === "mono") {
    const resolved: ResolvedSource[] = [];
    for (const fullType of types) {
      parseFullType(fullType);
      let matchedNs = "";
      let matchedName = fullType;
      let sourcePath: string | null = null;
      for (let dot = fullType.lastIndexOf(".");; dot = dot > 0 ? fullType.lastIndexOf(".", dot - 1) : -1) {
        const namespace = dot === -1 ? "" : fullType.slice(0, dot);
        const name = dot === -1 ? fullType : fullType.slice(dot + 1);
        const candidate = await csharp.findTypeSource(namespace, name);
        if (candidate) {
          matchedNs = namespace;
          matchedName = name;
          sourcePath = candidate;
          break;
        }
        if (dot === -1) break;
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

  if (!layout.il2cppDatabase) {
    throw new Error("IL2CPP reconstruction requires datasets.il2cppDatabase");
  }
  const database = new DatabaseSync(layout.il2cppDatabase, { readOnly: true });
  try {
    const resolved: ResolvedSource[] = [];
    for (const fullType of types) {
      parseFullType(fullType);
      const match = resolveAssemblyType(database, fullType, image);
      if (!match) throw new Error(`Type '${fullType}' is not present in ${image}`);

      const sourcePath = await csharp.findTypeSource(match.namespace, match.name);
      if (!sourcePath) {
        throw new Error(`No decompiled source for '${fullType}' under ${layout.sourceRoot}`);
      }
      const sourceBytes = (await Deno.stat(sourcePath)).size;
      resolved.push({
        fullType,
        namespace: match.namespace,
        name: match.name,
        sourcePath,
        sourceRelative: relative(layout.repoRoot, sourcePath),
        sourceBytes,
      });
    }
    return resolved;
  } finally {
    database.close();
  }
}

function assertServerTaskOrder(
  serverTasks: ServerTask[],
  staged: Pick<PreparedTask, "source">[],
): void {
  if (serverTasks.length !== staged.length) {
    throw new Error(`Reconstruction server returned ${serverTasks.length} tasks for ${staged.length} candidates`);
  }
  for (const [index, task] of staged.entries()) {
    if (serverTasks[index].connection.fullType !== task.source.fullType) {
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
  providerAbortSignal: AbortSignal;
  getProviderAbortReason: () => string | undefined;
  onFatalProviderError: (reason: string) => void;
}): Promise<TaskResult[]> {
  const { options, prepared, slots, serverTasks, providerAbortSignal, getProviderAbortReason } = context;
  const results = new Array<TaskResult>(prepared.length);
  await runWithSlots(slots.length, prepared, async (task, slotIndex) => {
    if (options.signal?.aborted || providerAbortSignal.aborted) {
      results[task.index] = notRunResult(task, getProviderAbortReason());
      return;
    }
    const slot = slots[slotIndex];
    const serverTask = serverTasks[task.index];
    options.progress?.(
      `[${task.index + 1}/${prepared.length}] ${task.source.fullType}: started (budget=${task.stepBudget} steps)`,
    );
    const result = await runTask(context, task, slot, serverTask);
    options.progress?.(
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

async function runTask(
  context: {
    options: BatchOptions;
    agent: AgentFiles;
    openCodeServer: OpenCodeServerHandle;
    serverWorkDir: string;
    privateRoot: string;
    allSecrets: string[];
    singleBudget: boolean;
    providerAbortSignal: AbortSignal;
    onFatalProviderError: (reason: string) => void;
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
    providerAbortSignal,
    onFatalProviderError,
  } = context;
  const start = performance.now();
  const secrets = [...allSecrets, openCodeServer.password].filter((secret) => secret.length >= 6);

  await Deno.copyFile(task.source.sourcePath, slot.candidatePath);
  slot.mcpSlot.bindTask(task.index);

  const agentName = reconstructSlotAgentName(agent.agent.name, slot.index, task.stepBudget, singleBudget);
  const prompt = renderTemplate(agent.prompt, {
    fullType: task.source.fullType,
    candidateFile: slot.candidateRelPath,
    mcpPrefix: slot.mcpServerName,
  });
  const title = `reconstruct-${task.name}-${crypto.randomUUID().slice(0, 8)}`;

  const stallAbort = new AbortController();
  let stalledReason: string | undefined;
  serverTask.onStall((reason) => {
    stalledReason = reason;
    stallAbort.abort(reason);
  });
  const abortSignals = [stallAbort.signal, providerAbortSignal];
  if (options.signal) abortSignals.push(options.signal);
  const taskSignal = AbortSignal.any(abortSignals);

  let worker;
  try {
    try {
      worker = await runWorker({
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
        onFatalProviderError,
      });
    } catch (error) {
      worker = {
        started: false,
        exitCode: null,
        timedOut: false,
        aborted: taskSignal.aborted,
        stdout: "",
        stderr: "",
        error: redactSecrets(String(error), secrets),
        metrics: emptyMetrics(),
      };
    }

    const batchAborted = Boolean(options.signal?.aborted) || providerAbortSignal.aborted;
    const stalled = Boolean(stalledReason) && !batchAborted;
    const outputs = await writeWorkerLogs(task.outputDir, worker);
    const candidate = await persistCandidate(privateRoot, slot.candidatePath, task.outputDir);
    const notes = await persistNotes(serverTask.connection.notesPath, task.outputDir, secrets);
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
      worker: toWorkerSummary(worker, { stalled, secrets }),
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
  worker: Awaited<ReturnType<typeof runWorker>>,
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
  try {
    await copyFileNew(serverTask.connection.nativeFactsPath, join(outputDir, "native-facts.json"));
    nativeFacts = true;
  } catch (caught) {
    if (!(caught instanceof Deno.errors.NotFound)) {
      const copyError = redactSecrets(String(caught), secrets);
      error = error ? `${error}; ${copyError}` : copyError;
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
    scriptingBackend: options.game.scriptingBackend ?? "il2cpp",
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
  options.progress?.(
    `Summary: passed=${summary.counts.passed} check-failed=${summary.counts.checkFailed} ` +
      `infra-failed=${summary.counts.infraFailed} not-run=${summary.counts.notRun}`,
  );
  return summary;
}
