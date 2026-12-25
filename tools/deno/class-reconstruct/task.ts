import { exists } from "@std/fs";
import { dirname, join, relative } from "@std/path";
import type { GameIdentity, ScriptingBackend } from "../lib/config.ts";
import {
  emptyWorkerSummary,
  type ProviderAbortHandle,
  toWorkerSummary,
  type WorkerSummary,
  writeWorkerLogs,
} from "../lib/opencode/batch.ts";
import { type AgentFiles, redactSecrets, renderTemplate } from "../lib/opencode/config.ts";
import { type OpenCodeServerHandle, runWorkerSafe, type WorkerOutcome } from "../lib/opencode/process.ts";
import { copyFileNew, writeNewText } from "../lib/paths.ts";
import type { ReconstructLogger } from "../lib/reconstruct/backend.ts";
import type { CheckReport } from "../lib/reconstruct/checker.ts";
import type { GameLayout } from "../lib/reconstruct/config.ts";
import type { ResolvedTypeSource } from "../lib/reconstruct/discovery.ts";
import type { TaskNote } from "../lib/reconstruct/mcp_tools.ts";
import type { ReconstructionSlotHandle, startReconstructionServer } from "../lib/reconstruct/server.ts";
import { reconstructSlotAgentName, type ReconstructSlotConfigSpec } from "./agent.ts";
import type { StepBudgetConfig } from "./config.ts";

export type TaskStatus = "passed" | "check-failed" | "infra-failed" | "not-run";
export type BatchStatus = "passed" | "failed" | "aborted";

export type ServerTask = Awaited<ReturnType<typeof startReconstructionServer>>["tasks"][number];

export interface PreparedTask {
  index: number;
  source: ResolvedTypeSource;
  name: string;
  stepBudget: number;
  outputDir: string;
}

export type ReconstructSlotRuntime = ReconstructSlotConfigSpec & {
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
  aborted: boolean;
  counts: {
    passed: number;
    checkFailed: number;
    infraFailed: number;
    notRun: number;
  };
  tasks: TaskResult[];
}

export interface ReconstructTaskContext {
  options: {
    assembly?: string;
    model: string;
    timeoutMinutes: number;
    opencode: string;
    hostEnv: Record<string, string>;
    layout: GameLayout;
    logger?: ReconstructLogger;
  };
  agent: AgentFiles;
  openCodeServer: OpenCodeServerHandle;
  serverWorkDir: string;
  privateRoot: string;
  allSecrets: string[];
  singleBudget: boolean;
  providerAbort: ProviderAbortHandle;
}

export function notRunResult(task: PreparedTask, reason?: string): TaskResult {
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

export async function runReconstructTask(
  context: ReconstructTaskContext,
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

export function buildBatchSummary(input: {
  options: {
    game: GameIdentity;
    assembly?: string;
    model: string;
    concurrency: number;
    steps: number | null;
    stepBudget: StepBudgetConfig;
    maxStalledChecks: number;
  };
  agentName: string;
  batchDirectory: string;
  batchId: string;
  startedAt: string;
  tasks: TaskResult[];
  aborted: boolean;
}): BatchSummary {
  const { options, tasks, aborted } = input;
  const counts = { passed: 0, checkFailed: 0, infraFailed: 0, notRun: 0 };
  for (const task of tasks) {
    if (task.status === "passed") counts.passed++;
    else if (task.status === "check-failed") counts.checkFailed++;
    else if (task.status === "infra-failed") counts.infraFailed++;
    else counts.notRun++;
  }
  return {
    schemaVersion: 1,
    scriptingBackend: options.game.scriptingBackend,
    batchId: input.batchId,
    assembly: options.assembly?.trim() || "Assembly-CSharp",
    batchDirectory: input.batchDirectory,
    status: aborted ? "aborted" : counts.passed === tasks.length ? "passed" : "failed",
    startedAt: input.startedAt,
    finishedAt: new Date().toISOString(),
    model: options.model,
    agent: input.agentName,
    concurrency: options.concurrency,
    steps: options.steps,
    stepBudget: options.stepBudget,
    maxStalledChecks: options.maxStalledChecks,
    aborted,
    counts,
    tasks,
  };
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
