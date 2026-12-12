import { pooledMap } from "@std/async/pool";
import { join, relative } from "@std/path";
import { DatabaseSync } from "node:sqlite";
import type { GameIdentity, Override } from "../lib/config.ts";
import {
  type AgentFiles,
  emptyMetrics,
  loadAgentFiles,
  type ProvidersMap,
  redactSecrets,
  renderTemplate,
  resolveProviderCredentials,
  runWorker,
  validateModelSelection,
  type WorkerMetrics,
} from "../lib/opencode.ts";
import {
  assertFileExists,
  assertFileWithin,
  copyFileNew,
  createExclusiveDir,
  isWithin,
  sanitizeName,
  writeNewText,
} from "../lib/paths.ts";
import { parseFullType, parseModelRef } from "../lib/reconstruction.ts";
import type { CheckReport } from "../mcp-reconstruct/checker.ts";
import { readGameLayout } from "../mcp-reconstruct/config.ts";
import { resolveAssemblyType } from "../mcp-reconstruct/il2cpp.ts";
import type { TaskNote } from "../mcp-reconstruct/mcp_tools.ts";
import { startReconstructionServer } from "../mcp-reconstruct/server.ts";
import { buildWorkerConfig } from "./agent.ts";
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
  idaUrl: string;
  checkerDll: string;
  agentDir?: string;
  agent?: AgentFiles;
  providers: ProvidersMap;
  env: Record<string, string>;
  hostEnv: Record<string, string>;
  profiles?: string[];
  overrides?: Override[];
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
  workDir: string;
  runtimeDir: string;
  candidatePath: string;
  outputDir: string;
}

export interface TaskResult {
  index: number;
  fullType: string;
  directory: string;
  source: string;
  status: TaskStatus;
  durationMs: number;
  stepBudget?: number;
  error?: string;
  worker: {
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
  };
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
  idaUrl: string;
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

  const selection = parseModelRef(options.model);
  const provider = validateModelSelection(options.providers, selection);
  const credentials = resolveProviderCredentials(provider, options.env, options.hostEnv);
  await assertFileExists(options.checkerDll);
  try {
    await assertFileExists(options.opencode);
  } catch (error) {
    throw new Error(
      `OpenCode binary not found at '${options.opencode}'. Install it with ./vendor/opencode/fetch.sh (${
        String(error)
      })`,
      { cause: error },
    );
  }

  const baseLayout = await readGameLayout({
    profiles: options.profiles,
    overrides: [...(options.overrides ?? []), ["mcpReconstruct.assembly", assembly]],
  });
  const decompiledRoot = options.decompiledRoot ?? baseLayout.decompiledRoot;
  const sourceRoot = await Deno.realPath(join(decompiledRoot, assembly));
  const layout = { ...baseLayout, sourceRoot };
  const sources = await resolveTypeSources(layout, options.types, assembly);

  const startedAt = new Date().toISOString();
  const batchId = `${startedAt.replaceAll(":", "-").replaceAll(".", "-")}-${crypto.randomUUID().slice(0, 8)}`;

  await Deno.mkdir(options.tempRoot, { recursive: true });
  const privateRoot = await Deno.realPath(
    await Deno.makeTempDir({ dir: options.tempRoot, prefix: "class-reconstruct-" }),
  );

  try {
    const staged = await stagePrivateTasks(privateRoot, sources);
    options.progress?.(`Starting reconstruction server for ${staged.length} task(s) in ${assembly}...`);
    await using server = await startReconstructionServer({
      preloaded: {
        layout,
        hexraysHelpers: baseLayout.hexraysHelpers,
      },
      inline: {
        idaUrl: options.idaUrl,
        assembly,
        sourceRoot,
        checkerDll: options.checkerDll,
        workspaceRoot: privateRoot,
        tasks: staged.map(({ source, workDir }) => ({
          fullType: source.fullType,
          directory: relative(privateRoot, workDir),
        })),
      },
      signal: options.signal,
      maxStalledChecks: options.maxStalledChecks ?? 0,
      log: (level, message) => {
        if (level === "warn") (options.warn ?? options.progress)?.(message);
        else options.progress?.(message);
      },
    });
    assertServerTaskOrder(server.tasks, staged);

    const batchDirectory = await createExclusiveDir(options.output, batchId);
    options.progress?.(`Batch: ${batchDirectory}`);
    const prepared: PreparedTask[] = [];
    for (const task of staged) {
      const outputDir = await createExclusiveDir(batchDirectory, task.name);
      prepared.push({ ...task, outputDir });
    }

    options.progress?.(`Starting ${prepared.length} task(s) with concurrency ${options.concurrency}`);
    const results = await runTasks({
      options,
      agent,
      credentials,
      referenceRoot: layout.sourceRoot,
      privateRoot,
      prepared,
      serverTasks: server.tasks,
    });
    return await writeSummary(options, agent.agent.name, batchDirectory, batchId, startedAt, results);
  } finally {
    try {
      await Deno.remove(privateRoot, { recursive: true });
    } catch (error) {
      if (!(error instanceof Deno.errors.NotFound)) {
        options.progress?.(`Could not remove private batch directory ${privateRoot}: ${String(error)}`);
      }
    }
  }
}

async function resolveTypeSources(
  layout: { repoRoot: string; sourceRoot: string; il2cppDatabase: string },
  types: string[],
  assembly: string,
): Promise<ResolvedSource[]> {
  const image = `${assembly}.dll`;
  const database = new DatabaseSync(layout.il2cppDatabase, { readOnly: true });
  try {
    const resolved: ResolvedSource[] = [];
    for (const fullType of types) {
      parseFullType(fullType);
      const match = resolveAssemblyType(database, fullType, image);
      if (!match) throw new Error(`Type '${fullType}' is not present in ${image}`);

      const outerName = match.name.split(".")[0].replace(/<.*$/, "");
      const sourcePath = join(
        layout.sourceRoot,
        ...match.namespace.split(".").filter(Boolean),
        `${outerName}.cs`,
      );
      if (!isWithin(layout.sourceRoot, sourcePath)) {
        throw new Error(`Resolved source escapes the decompiled reference tree: ${sourcePath}`);
      }
      let sourceBytes = 0;
      try {
        await assertFileWithin(layout.sourceRoot, sourcePath);
        sourceBytes = (await Deno.stat(sourcePath)).size;
      } catch (error) {
        if (error instanceof Deno.errors.NotFound) {
          throw new Error(`No decompiled source for '${fullType}' at ${sourcePath}`);
        }
        throw error;
      }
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

async function stagePrivateTasks(
  privateRoot: string,
  sources: ResolvedSource[],
): Promise<Omit<PreparedTask, "outputDir">[]> {
  const privateTasks = join(privateRoot, "tasks");
  await Deno.mkdir(privateTasks);
  const staged: Omit<PreparedTask, "outputDir">[] = [];
  const padWidth = Math.max(2, String(sources.length).length);
  for (const [index, source] of sources.entries()) {
    const name = `${String(index + 1).padStart(padWidth, "0")}-${sanitizeName(source.fullType)}`;
    const taskRoot = await createExclusiveDir(privateTasks, name);
    const workDir = await createExclusiveDir(taskRoot, "work");
    const runtimeDir = await createExclusiveDir(taskRoot, "runtime");
    const candidatePath = join(workDir, "Candidate.cs");
    await copyFileNew(source.sourcePath, candidatePath);
    staged.push({ index, source, name, workDir, runtimeDir, candidatePath });
  }
  return staged;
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
  credentials: Record<string, string>;
  referenceRoot: string;
  privateRoot: string;
  prepared: PreparedTask[];
  serverTasks: ServerTask[];
}): Promise<TaskResult[]> {
  const { options, prepared, serverTasks } = context;
  return await Array.fromAsync(
    pooledMap(Math.min(options.concurrency, prepared.length), prepared, async (task) => {
      if (options.signal?.aborted) return notRunResult(task);
      const serverTask = serverTasks[task.index];
      const taskSteps = resolveTaskSteps(task.source.sourceBytes, options.steps, options.stepBudget);
      options.progress?.(
        `[${task.index + 1}/${prepared.length}] ${task.source.fullType}: started (budget=${taskSteps} steps)`,
      );
      const result = await runTask(context, task, serverTask, taskSteps);
      options.progress?.(
        `[${task.index + 1}/${prepared.length}] ${task.source.fullType}: ${result.status} ` +
          `(${(result.durationMs / 1000).toFixed(1)}s)`,
      );
      return result;
    }),
  );
}

function notRunResult(task: PreparedTask): TaskResult {
  return {
    index: task.index,
    fullType: task.source.fullType,
    directory: task.name,
    source: task.source.sourceRelative,
    status: "not-run",
    durationMs: 0,
    worker: {
      started: false,
      exitCode: null,
      timedOut: false,
      aborted: true,
      error: "Batch was stopped before this task started",
      steps: 0,
      toolCalls: 0,
      tokens: emptyMetrics().tokens,
      cost: 0,
    },
  };
}

async function runTask(
  context: {
    options: BatchOptions;
    agent: AgentFiles;
    credentials: Record<string, string>;
    referenceRoot: string;
    privateRoot: string;
  },
  task: PreparedTask,
  serverTask: ServerTask,
  taskSteps: number,
): Promise<TaskResult> {
  const { options, agent, credentials, referenceRoot, privateRoot } = context;
  const start = performance.now();
  const authorization = serverTask.connection.headers.Authorization ?? "";
  const token = authorization.replace(/^Bearer\s+/i, "");
  const secrets = [...Object.values(credentials), token].filter((secret) => secret.length >= 6);

  const workerConfig = buildWorkerConfig({
    agent: agent.agent,
    game: options.game,
    assembly: options.assembly?.trim() || "Assembly-CSharp",
    providers: options.providers,
    model: options.model,
    steps: taskSteps,
    connection: {
      url: serverTask.connection.url,
      headers: { ...serverTask.connection.headers },
    },
    candidatePath: task.candidatePath,
    referenceRoot,
  });
  const prompt = renderTemplate(agent.prompt, { fullType: task.source.fullType });
  const title = `reconstruct-${task.name}-${crypto.randomUUID().slice(0, 8)}`;

  const stallAbort = new AbortController();
  let stalledReason: string | undefined;
  serverTask.onStall((reason) => {
    stalledReason = reason;
    stallAbort.abort(reason);
  });
  const taskSignal = options.signal ? AbortSignal.any([options.signal, stallAbort.signal]) : stallAbort.signal;

  let worker;
  try {
    worker = await runWorker({
      opencode: options.opencode,
      agentName: agent.agent.name,
      model: options.model,
      workDir: task.workDir,
      runtimeDir: task.runtimeDir,
      config: workerConfig,
      prompt,
      title,
      timeoutMs: options.timeoutMinutes * 60_000,
      credentials,
      hostEnv: options.hostEnv,
      secrets,
      signal: taskSignal,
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

  const batchAborted = options.signal?.aborted ?? false;
  const stalled = Boolean(stalledReason) && !batchAborted;
  const outputs = await writeWorkerOutputs(task.outputDir, worker);
  const candidate = await persistCandidate(privateRoot, task);
  const notes = await persistNotes(serverTask.connection.notesPath, task.outputDir, secrets);
  const shouldCheck = worker.started && !batchAborted && (!worker.aborted || stalled);
  const check = shouldCheck
    ? await runFinalCheck(serverTask, task.outputDir, secrets)
    : { nativeFacts: false, checkFile: false, checkErrorFile: false };
  const status = classify(worker, check, outputs.error, candidate.error, stalled);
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
    stepBudget: taskSteps,
    ...(errors.length > 0 ? { error: redactSecrets(errors.join("; "), secrets) } : {}),
    worker: {
      started: worker.started,
      exitCode: worker.exitCode,
      timedOut: worker.timedOut,
      aborted: worker.aborted,
      ...(stalled ? { stalled: true } : {}),
      ...(worker.error ? { error: worker.error } : {}),
      steps: worker.metrics.steps,
      toolCalls: worker.metrics.toolCalls,
      tokens: worker.metrics.tokens,
      cost: worker.metrics.cost,
      ...(worker.metrics.errors.length > 0
        ? { eventErrors: worker.metrics.errors.map((error) => redactSecrets(error, secrets)) }
        : {}),
    },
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
}

function classify(
  worker: Awaited<ReturnType<typeof runWorker>>,
  check: { report?: CheckReport; error?: string },
  outputError: string | undefined,
  candidateError: string | undefined,
  stalled = false,
): TaskStatus {
  if (outputError || candidateError || check.error) return "infra-failed";
  if (!worker.started || worker.timedOut) return "infra-failed";
  if (stalled) return check.report?.passed ? "passed" : "check-failed";
  if (worker.aborted || worker.exitCode !== 0) return "infra-failed";
  if (check.report?.passed) return "passed";
  return "check-failed";
}

async function writeWorkerOutputs(
  outputDir: string,
  worker: Awaited<ReturnType<typeof runWorker>>,
): Promise<{ stdoutWritten: boolean; stderrWritten: boolean; error?: string }> {
  const errors: string[] = [];
  let stdoutWritten = false;
  let stderrWritten = false;
  try {
    await writeNewText(join(outputDir, "stdout.jsonl"), worker.stdout);
    stdoutWritten = true;
  } catch (error) {
    errors.push(String(error));
  }
  try {
    await writeNewText(join(outputDir, "stderr.log"), worker.stderr);
    stderrWritten = true;
  } catch (error) {
    errors.push(String(error));
  }
  return { stdoutWritten, stderrWritten, ...(errors.length > 0 ? { error: errors.join("; ") } : {}) };
}

async function persistCandidate(
  privateRoot: string,
  task: PreparedTask,
): Promise<{ written: boolean; error?: string }> {
  try {
    await copyFileNew(task.candidatePath, join(task.outputDir, "Candidate.cs"), privateRoot);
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
): Promise<BatchSummary> {
  const counts = { passed: 0, checkFailed: 0, infraFailed: 0, notRun: 0 };
  for (const task of tasks) {
    if (task.status === "passed") counts.passed++;
    else if (task.status === "check-failed") counts.checkFailed++;
    else if (task.status === "infra-failed") counts.infraFailed++;
    else counts.notRun++;
  }
  const aborted = options.signal?.aborted ?? false;
  const summary: BatchSummary = {
    schemaVersion: 1,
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
    idaUrl: options.idaUrl,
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
