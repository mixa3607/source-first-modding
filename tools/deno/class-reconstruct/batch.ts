import { join } from "@std/path";
import { runWithSlots } from "../lib/concurrency.ts";
import type { GameIdentity } from "../lib/config.ts";
import {
  createIncrementalSummaryWriter,
  createOpenCodeBatchWorkspace,
  createProviderAbortController,
  extractBearerSecret,
  makeBatchId,
  prepareOpenCodeBatch,
  type ProviderAbortHandle,
} from "../lib/opencode/batch.ts";
import { type AgentFiles, loadAgentFiles, type ProvidersMap } from "../lib/opencode/config.ts";
import { type OpenCodeServerHandle, startOpenCodeServer } from "../lib/opencode/process.ts";
import { createExclusiveDir, sanitizeName, writeNewText } from "../lib/paths.ts";
import {
  filterByPrefixes,
  formatPrefixFilterSummary,
  matchesTypePrefix,
  normalizeTypePrefix,
} from "../lib/prefix_filter.ts";
import type { ReconstructLogger } from "../lib/reconstruct/backend.ts";
import type { GameLayout } from "../lib/reconstruct/config.ts";
import { discoverReconstructTypes, resolveTypeSources } from "../lib/reconstruct/discovery.ts";
import { startReconstructionServer } from "../lib/reconstruct/server.ts";
import { buildReconstructServerConfig } from "./agent.ts";
import { resolveTaskSteps, type StepBudgetConfig } from "./config.ts";
import {
  type BatchSummary,
  buildBatchSummary,
  notRunResult,
  type PreparedTask,
  type ReconstructSlotRuntime,
  runReconstructTask,
  type ServerTask,
  type TaskResult,
} from "./task.ts";

export interface BatchOptions {
  game: GameIdentity;
  assembly?: string;
  all?: boolean;
  types: string[];
  includePrefixes?: string[];
  excludePrefixes?: string[];
  concurrency: number;
  model: string;
  steps: number | null;
  stepBudget: StepBudgetConfig;
  maxStalledChecks: number;
  timeoutMinutes: number;
  opencode: string;
  output: string;
  tempRoot: string;
  workRoot?: string;
  managedDir?: string | null;
  agentDir?: string;
  agent?: AgentFiles;
  providers: ProvidersMap;
  env: Record<string, string>;
  hostEnv: Record<string, string>;
  layout: GameLayout;
  signal?: AbortSignal;
  logger?: ReconstructLogger;
}

export async function runBatch(options: BatchOptions): Promise<BatchSummary> {
  const assembly = options.assembly?.trim() || "Assembly-CSharp";
  const all = options.all ?? false;
  const includePrefixes = options.includePrefixes ?? [];
  const excludePrefixes = options.excludePrefixes ?? [];
  if (all && options.types.length > 0) {
    throw new Error("Cannot combine all=true with an explicit types list");
  }
  if (!all && options.types.length === 0) {
    throw new Error(`Set all=true or provide at least one fully-qualified ${assembly} type`);
  }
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
  const effectiveLayout: GameLayout = options.managedDir !== undefined
    ? { ...layout, managedDir: options.managedDir }
    : layout;
  let candidateTypes: string[];
  if (all) {
    options.logger?.info(
      `Discovering reconstructable ${effectiveLayout.scriptingBackend} types in ${assembly} under ${sourceRoot}...`,
    );
    candidateTypes = await discoverReconstructTypes({
      layout: effectiveLayout,
      assembly,
      tempRoot: options.tempRoot,
      logger: options.logger,
    });
    options.logger?.info(`Discovered ${candidateTypes.length} type(s) in ${assembly}`);
  } else {
    candidateTypes = options.types;
  }

  const targetTypes = filterByPrefixes(
    candidateTypes,
    includePrefixes,
    excludePrefixes,
    matchesTypePrefix,
    normalizeTypePrefix,
  );
  if (includePrefixes.length > 0 || excludePrefixes.length > 0) {
    options.logger?.info(
      `Filtered ${candidateTypes.length} type(s) to ${targetTypes.length} matching type(s) ` +
        `(includePrefixes=${JSON.stringify(includePrefixes)}, ` +
        `excludePrefixes=${JSON.stringify(excludePrefixes)})`,
    );
  }
  if (targetTypes.length === 0) {
    const filterSuffix = formatPrefixFilterSummary(includePrefixes, excludePrefixes);
    throw new Error(
      `No target ${assembly} types matched${filterSuffix} (candidates=${candidateTypes.length})`,
    );
  }

  const sources = await resolveTypeSources(layout, targetTypes);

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
  await using server = await startReconstructionServer({
    layout: effectiveLayout,
    assembly,
    workspaceRoot: workspace.serverWorkDir,
    workRoot: options.workRoot ?? workspace.privateRoot,
    tasks: taskSpecs.map(({ source }) => ({ fullType: source.fullType })),
    slots: workspace.slots.map((slotDirs) => ({
      directory: slotDirs.slotName,
      mcpServerName: `reconstruct_${slotDirs.index}`,
    })),
    signal: options.signal,
    maxStalledChecks: options.maxStalledChecks,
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
  const results: (TaskResult | undefined)[] = [];
  const summaryWriter = createIncrementalSummaryWriter<BatchSummary>(
    join(batchDirectory, "summary.json"),
    options.logger,
  );
  const buildSnapshot = (aborted: boolean): BatchSummary =>
    buildBatchSummary({
      options,
      agentName: agent.agent.name,
      batchDirectory,
      batchId,
      startedAt,
      tasks: results.filter((task): task is TaskResult => task !== undefined),
      aborted,
    });

  await runTasks({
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
    results,
    onTaskFinished: async (result) => {
      if (result.status === "not-run" || providerAbort.signal.aborted) return;
      await summaryWriter.writeIntermediate(() => buildSnapshot(false));
    },
  });
  const finalAborted = Boolean(options.signal?.aborted) || providerAbort.abortedByProvider;
  const summary = await summaryWriter.writeFinal(() => buildSnapshot(finalAborted));
  options.logger?.info(
    `Summary: passed=${summary.counts.passed} check-failed=${summary.counts.checkFailed} ` +
      `infra-failed=${summary.counts.infraFailed} not-run=${summary.counts.notRun}`,
  );
  return summary;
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
  results: (TaskResult | undefined)[];
  onTaskFinished: (result: TaskResult) => Promise<void>;
}): Promise<void> {
  const { options, prepared, slots, serverTasks, providerAbort, results, onTaskFinished } = context;
  await runWithSlots(slots.length, prepared, async (task, slotIndex) => {
    if (providerAbort.signal.aborted) {
      const result = notRunResult(task, providerAbort.reason);
      results[task.index] = result;
      await onTaskFinished(result);
      return;
    }
    const slot = slots[slotIndex];
    const serverTask = serverTasks[task.index];
    options.logger?.info(
      `[${task.index + 1}/${prepared.length}] ${task.source.fullType}: started (budget=${task.stepBudget} steps)`,
    );
    const result = await runReconstructTask(context, task, slot, serverTask);
    options.logger?.info(
      `[${task.index + 1}/${prepared.length}] ${task.source.fullType}: ${result.status} ` +
        `(${(result.durationMs / 1000).toFixed(1)}s)`,
    );
    results[task.index] = result;
    await onTaskFinished(result);
  });
}
