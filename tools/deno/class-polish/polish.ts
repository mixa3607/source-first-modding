import type { Logger } from "@std/log";
import { basename, dirname, join, resolve } from "@std/path";
import { runWithSlots, Semaphore } from "../lib/concurrency.ts";
import {
  createIncrementalSummaryWriter,
  createOpenCodeBatchWorkspace,
  createProviderAbortController,
  emptyWorkerSummary,
  extractBearerSecret,
  makeBatchId,
  prepareOpenCodeBatch,
  type ProviderAbortHandle,
  toWorkerSummary,
  writeWorkerLogs,
} from "../lib/opencode/batch.ts";
import { loadAgentFiles, redactSecrets } from "../lib/opencode/config.ts";
import {
  type OpenCodeServerHandle,
  runWorkerSafe,
  startOpenCodeServer,
  type WorkerOutcome,
} from "../lib/opencode/process.ts";
import {
  assertFileExists,
  assertFileWithin,
  createExclusiveDir,
  removeIfExists,
  sanitizeName,
  writeNewText,
} from "../lib/paths.ts";
import {
  filterByPrefixes,
  formatPrefixFilterSummary,
  matchesPathPrefix,
  normalizePathPrefix,
} from "../lib/prefix_filter.ts";
import { buildPolishServerConfig, type PolishSlotConfigSpec, renderPolishPrompt } from "./agent.ts";
import type { ClassPolishConfig } from "./config.ts";
import {
  type LastVerifiedPlan,
  type PolishMcpSlotHandle,
  startPolishMcpServer,
  type VerificationAttempt,
} from "./mcp_server.ts";
import { applyAndVerifyPlan, type ApplyResult, type InspectResult, inspectTarget, scanProject } from "./sfm_polish.ts";
import {
  buildNotRunResult,
  buildPolishSummary,
  classifyPolishTask,
  type PolishBatchSummary,
  type PolishTaskResult,
} from "./summary.ts";

const emptyPlanJson = JSON.stringify({ renames: [], comments: [] }, null, 2) + "\n";

interface PolishTarget {
  index: number;
  relativePath: string;
  targetPath: string;
  id: string;
}

type PolishSlotRuntime = PolishSlotConfigSpec & {
  polishedTempPath: string;
  clientRuntimeDir: string;
};

interface PolishTaskContext {
  config: ClassPolishConfig;
  hostEnv: Record<string, string>;
  logger: Logger;
  providerAbort: ProviderAbortHandle;
  promptTemplate: string;
  serverWorkDir: string;
  batchDirectory: string;
  openCodeServer: OpenCodeServerHandle;
  verifySemaphore: Semaphore;
  allSecrets: string[];
  redactionSecrets: string[];
}

export async function runPolishBatch(
  config: ClassPolishConfig,
  hostEnv: Record<string, string>,
  logger: Logger,
  signal?: AbortSignal,
): Promise<PolishBatchSummary> {
  await assertFileExists(config.project);

  const { credentials, secrets } = await prepareOpenCodeBatch({
    opencode: config.opencode,
    model: config.model,
    providers: config.providers,
    env: config.env,
    hostEnv,
  });

  const assemblyRoot = await Deno.realPath(dirname(config.project));
  const agentFiles = await loadAgentFiles(config.agentDir);
  const assembly = basename(config.project, ".csproj");
  const startedMs = Date.now();
  const startedAt = new Date(startedMs).toISOString();
  const batchId = makeBatchId(startedAt);

  let relativeFiles: string[];
  if (config.all) {
    logger.info(`Discovering all non-generated C# files in ${assembly}...`);
    const scan = await scanProject(
      config.repoRoot,
      config.project,
      0,
      signal,
      config.renameObfuscatedPrivateMembers,
    );
    const discoveredFiles = scan.entries.map((entry) => entry.relativePath).sort();
    logger.info(
      `Discovered ${discoveredFiles.length} file(s) (${scan.filesWithUninformative} with uninformative names)`,
    );
    relativeFiles = filterByPrefixes(
      discoveredFiles,
      config.includePrefixes,
      config.excludePrefixes,
      matchesPathPrefix,
      normalizePathPrefix,
    );
    if (config.includePrefixes.length > 0 || config.excludePrefixes.length > 0) {
      logger.info(
        `Filtered ${discoveredFiles.length} file(s) to ${relativeFiles.length} matching file(s) ` +
          `(includePrefixes=${JSON.stringify(config.includePrefixes)}, ` +
          `excludePrefixes=${JSON.stringify(config.excludePrefixes)})`,
      );
    }
    if (relativeFiles.length === 0) {
      const filterSuffix = formatPrefixFilterSummary(config.includePrefixes, config.excludePrefixes);
      throw new Error(
        `No target C# files matched in ${assembly}${filterSuffix} (discovered ${discoveredFiles.length} file(s))`,
      );
    }
  } else {
    relativeFiles = config.files;
    if (relativeFiles.length === 0) {
      throw new Error(`No target C# files to polish in ${assembly}`);
    }
  }

  const padWidth = Math.max(2, String(relativeFiles.length).length);
  const targets: PolishTarget[] = await Promise.all(
    relativeFiles.map(async (relPath, index) => {
      const targetPath = await assertFileWithin(assemblyRoot, resolve(assemblyRoot, relPath));
      const slug = sanitizeName(relPath.replace(/\.cs$/i, "").replaceAll("/", "."));
      const id = `${String(index + 1).padStart(padWidth, "0")}-${slug}`;
      return { index, relativePath: relPath, targetPath, id };
    }),
  );

  const slotCount = Math.min(config.concurrency, targets.length);
  const verifySemaphore = new Semaphore(config.verifyConcurrency);

  await using workspace = await createOpenCodeBatchWorkspace({
    tempRoot: config.tempRoot,
    prefix: "class-polish-",
    slotCount,
    onCleanupError: (error, privateRoot) => {
      logger.warn(`Could not remove private batch directory ${privateRoot}: ${String(error)}`);
    },
  });

  const preflightPlanPath = join(workspace.privateRoot, "preflight-plan.json");
  await writeNewText(preflightPlanPath, emptyPlanJson);
  logger.info(`Running baseline compile preflight on ${assembly}...`);
  const preflight = await applyAndVerifyPlan({
    repoRoot: config.repoRoot,
    projectPath: config.project,
    targetPath: targets[0].targetPath,
    planPath: preflightPlanPath,
    renameObfuscatedPrivateMembers: config.renameObfuscatedPrivateMembers,
    signal,
  });
  if (!preflight.passed) {
    const details = [
      ...preflight.compileErrors.slice(0, 10),
      ...preflight.validationErrors.slice(0, 10),
    ].join("\n  ");
    throw new Error(
      `Baseline compile preflight failed for ${assembly} (${preflight.compileErrors.length} compile error(s)); ` +
        `fix baseline compilation before running class-polish${details ? `:\n  ${details}` : ""}`,
    );
  }
  logger.info(`Baseline compile preflight passed (${preflight.elapsedMs} ms).`);

  await using mcpServer = startPolishMcpServer({
    repoRoot: config.repoRoot,
    projectPath: config.project,
    assembly,
    renameObfuscatedPrivateMembers: config.renameObfuscatedPrivateMembers,
    slotCount,
    verifySemaphore,
    signal,
  });

  const slots: PolishSlotRuntime[] = await Promise.all(
    mcpServer.slots.map(async (mcpSlot) => {
      const slotDirs = workspace.slots[mcpSlot.index];
      const planRelPath = `${slotDirs.slotName}/plan.json`;
      const planPath = join(slotDirs.slotDir, "plan.json");
      await writeNewText(planPath, emptyPlanJson);
      const mcpServerName = `polish_${mcpSlot.index}`;
      return {
        index: mcpSlot.index,
        agentName: `${agentFiles.agent.name}-${mcpSlot.index}`,
        mcpServerName,
        verifyToolName: `${mcpServerName}_verify_plan`,
        planRelPath,
        planPath,
        polishedTempPath: join(workspace.privateRoot, `${slotDirs.slotName}-Polished.cs`),
        clientRuntimeDir: slotDirs.clientRuntimeDir,
        connection: mcpSlot.connection,
      };
    }),
  );

  const serverConfig = buildPolishServerConfig({
    agent: agentFiles.agent,
    game: config.game,
    assembly,
    providers: config.providers,
    model: config.model,
    steps: config.steps,
    assemblyRoot,
    slots,
  });

  const allSecrets = [
    ...secrets,
    ...slots.map((s) => extractBearerSecret(s.connection)),
  ];

  logger.info(
    `Starting shared OpenCode server for ${slotCount} slot(s) (verifyConcurrency=${config.verifyConcurrency})...`,
  );
  await using openCodeServer = await startOpenCodeServer({
    opencode: config.opencode,
    workDir: workspace.serverWorkDir,
    runtimeDir: workspace.serverRuntimeDir,
    config: serverConfig,
    credentials,
    hostEnv,
    secrets: allSecrets,
    signal,
    onUnexpectedExit: (code, logs) => {
      logger.error(`Shared OpenCode server exited unexpectedly with status ${code}: ${logs}`);
    },
  });

  const batchDirectory = await createExclusiveDir(config.output, batchId);
  logger.info(`Batch directory: ${batchDirectory}`);

  const providerAbort = createProviderAbortController(signal, (reason) => {
    logger.warn(`Aborting remaining polish tasks: ${reason}`);
  });

  const results: (PolishTaskResult | undefined)[] = [];
  const taskCtx: PolishTaskContext = {
    config,
    hostEnv,
    logger,
    providerAbort,
    promptTemplate: agentFiles.prompt,
    serverWorkDir: workspace.serverWorkDir,
    batchDirectory,
    openCodeServer,
    verifySemaphore,
    allSecrets,
    redactionSecrets: [...allSecrets, openCodeServer.password],
  };

  const summaryWriter = createIncrementalSummaryWriter<PolishBatchSummary>(
    join(batchDirectory, "summary.json"),
    logger,
  );
  const buildSnapshot = (aborted: boolean): PolishBatchSummary =>
    buildPolishSummary({
      config,
      assembly,
      batchId,
      batchDirectory,
      startedMs,
      startedAt,
      aborted,
      results: results.filter((r): r is PolishTaskResult => r !== undefined),
    });

  let completedCount = 0;
  logger.info(
    `Launching ${targets.length} polish task(s) across ${slotCount} slot(s) (${config.model})...`,
  );

  await runWithSlots(slotCount, targets, async (task, slotIndex) => {
    const taskResult = await runPolishTask(taskCtx, task, slots[slotIndex], mcpServer.slots[slotIndex]);
    results[task.index] = taskResult;
    completedCount++;
    if (taskResult.status === "infra-failed" && !taskResult.worker.started) {
      logger.error(
        `[${completedCount}/${targets.length}] ${task.relativePath}: INSPECT FAILED (${taskResult.error})`,
      );
    } else if (taskResult.status !== "not-run" || taskResult.worker.started) {
      logger.info(
        `[${completedCount}/${targets.length}] ${taskResult.primaryType}: ${taskResult.status.toUpperCase()} ` +
          `(renames=${taskResult.appliedRenames}/${taskResult.uninformativeCandidates}, ` +
          `comments=${taskResult.appliedComments}, rejected=${taskResult.rejectedAttempts}, ` +
          `steps=${taskResult.worker.steps}, ${(taskResult.durationMs / 1000).toFixed(1)}s)`,
      );
    }
    if (taskResult.status !== "not-run" && !providerAbort.signal.aborted) {
      await summaryWriter.writeIntermediate(() => buildSnapshot(false));
    }
  });

  const finalAborted = Boolean(signal?.aborted) || providerAbort.abortedByProvider;
  return await summaryWriter.writeFinal(() => buildSnapshot(finalAborted));
}

async function runPolishTask(
  ctx: PolishTaskContext,
  task: PolishTarget,
  slot: PolishSlotRuntime,
  mcpSlot: PolishMcpSlotHandle,
): Promise<PolishTaskResult> {
  const { config, providerAbort, verifySemaphore, redactionSecrets } = ctx;
  const signal = providerAbort.signal;
  const isAborted = () => signal.aborted;
  const fallbackType = basename(task.relativePath, ".cs");
  if (isAborted()) {
    return buildNotRunResult(task.index, task.relativePath, fallbackType, task.id, providerAbort.reason);
  }

  let outputDir: string;
  const taskStart = Date.now();
  let inspect: InspectResult;
  try {
    outputDir = await createExclusiveDir(ctx.batchDirectory, task.id);
    inspect = await verifySemaphore.run(
      () =>
        inspectTarget(
          config.repoRoot,
          config.project,
          task.targetPath,
          config.maxIncomingNeighbors,
          signal,
          config.renameObfuscatedPrivateMembers,
        ),
      signal,
    );
    await writeNewText(join(outputDir, "inspect.json"), JSON.stringify(inspect, null, 2) + "\n");
    await Deno.writeTextFile(slot.planPath, emptyPlanJson);
  } catch (error) {
    const durationMs = Date.now() - taskStart;
    const message = redactSecrets(String(error), redactionSecrets);
    return {
      index: task.index,
      relativePath: task.relativePath,
      primaryType: fallbackType,
      directory: task.id,
      status: isAborted() ? "not-run" : "infra-failed",
      finishedAt: new Date().toISOString(),
      durationMs,
      uninformativeCandidates: 0,
      neighborCount: 0,
      incomingNeighborCount: 0,
      appliedRenames: 0,
      appliedComments: 0,
      rejectedAttempts: 0,
      attempts: [],
      checkedInstructions: 0,
      error: `Roslyn inspect/setup failed: ${message}`,
      worker: emptyWorkerSummary({ aborted: isAborted() }),
    };
  }

  await removeIfExists(slot.polishedTempPath);

  mcpSlot.bindTask({
    targetPath: task.targetPath,
    planPath: slot.planPath,
    polishedOutputPath: slot.polishedTempPath,
  });

  const primaryType = inspect.types[0] ?? fallbackType;
  const prompt = renderPolishPrompt(ctx.promptTemplate, task.relativePath, task.targetPath, inspect, {
    planFile: slot.planRelPath,
    verifyTool: slot.verifyToolName,
  });

  let outcome: WorkerOutcome;
  let attempts: VerificationAttempt[];
  let lastVerified: LastVerifiedPlan | null = null;
  try {
    outcome = await runWorkerSafe({
      opencode: config.opencode,
      agentName: slot.agentName,
      model: config.model,
      workDir: ctx.serverWorkDir,
      runtimeDir: slot.clientRuntimeDir,
      server: ctx.openCodeServer,
      prompt,
      title: `polish ${primaryType}`,
      timeoutMs: config.timeoutMinutes * 60_000,
      hostEnv: ctx.hostEnv,
      secrets: ctx.allSecrets,
      signal,
      onFatalProviderError: providerAbort.onFatalProviderError,
    });
  } finally {
    const unbound = mcpSlot.unbindTask();
    attempts = unbound.attempts;
    lastVerified = unbound.lastVerified;
  }

  let infraError: string | undefined;
  const recordInfraError = (context: string, error: unknown): void => {
    const message = `${context}: ${redactSecrets(String(error), redactionSecrets)}`;
    infraError = infraError ? `${infraError}; ${message}` : message;
  };

  const savedPlanPath = join(outputDir, "plan.json");
  let planText: string | null = null;
  let planSaved = false;
  const logWrite = await writeWorkerLogs(outputDir, outcome);
  if (logWrite.error) {
    recordInfraError("Failed to persist worker logs", logWrite.error);
  }
  try {
    await writeNewText(join(outputDir, "prompt.md"), prompt);

    planText = await Deno.readTextFile(slot.planPath);
    await writeNewText(savedPlanPath, planText);
    planSaved = true;
  } catch (error) {
    recordInfraError("Failed to persist worker artifacts", error);
  }

  // Authoritative final apply + IL verification against the saved snapshot.
  // Reuse the slot's last MCP verification when the saved plan text is byte-for-byte identical,
  // avoiding a redundant Roslyn compile + IL diff pass.
  let finalResult: ApplyResult | undefined;
  const shouldVerify = planSaved && outcome.started && !outcome.aborted && !outcome.timedOut &&
    !outcome.fatalProviderError && outcome.exitCode === 0 && !isAborted();
  if (shouldVerify) {
    const finalPolishedPath = join(outputDir, "Polished.cs");
    try {
      let reused = false;
      if (lastVerified !== null && planText !== null && lastVerified.planText === planText) {
        if (lastVerified.result.passed) {
          try {
            await Deno.copyFile(slot.polishedTempPath, finalPolishedPath);
            finalResult = { ...lastVerified.result, outputFile: finalPolishedPath };
            reused = true;
          } catch {
            reused = false;
          }
        } else {
          finalResult = { ...lastVerified.result, outputFile: null };
          reused = true;
        }
      }

      if (!reused) {
        finalResult = await verifySemaphore.run(
          () =>
            applyAndVerifyPlan({
              repoRoot: config.repoRoot,
              projectPath: config.project,
              targetPath: task.targetPath,
              planPath: savedPlanPath,
              outputPath: finalPolishedPath,
              renameObfuscatedPrivateMembers: config.renameObfuscatedPrivateMembers,
              signal,
            }),
          signal,
        );
      }

      await writeNewText(join(outputDir, "verify.json"), JSON.stringify(finalResult, null, 2) + "\n");
    } catch (error) {
      if (!isAborted()) {
        recordInfraError("Final IL verification error", error);
      }
    }
  }

  try {
    await writeNewText(join(outputDir, "attempts.json"), JSON.stringify(attempts, null, 2) + "\n");
  } catch (error) {
    recordInfraError("Failed to write attempts.json", error);
  }

  if (finalResult?.passed && finalResult.outputFile) {
    try {
      const diffText = await computeUnifiedDiff(task.targetPath, finalResult.outputFile);
      await writeNewText(join(outputDir, "diff.patch"), diffText);
    } catch (error) {
      recordInfraError("Failed to compute/write diff.patch", error);
    }
  }

  const durationMs = Date.now() - taskStart;
  const rejectedAttempts = attempts.filter((a) => !a.passed).length;
  const abortedOutcome = isAborted() && !finalResult && !outcome.fatalProviderError
    ? { ...outcome, aborted: true }
    : outcome;
  const { status, error: errorMsg } = classifyPolishTask(abortedOutcome, finalResult, infraError);

  return {
    index: task.index,
    relativePath: task.relativePath,
    primaryType,
    directory: task.id,
    status,
    finishedAt: new Date().toISOString(),
    durationMs,
    uninformativeCandidates: inspect.uninformativeCount,
    neighborCount: inspect.neighbors.length,
    incomingNeighborCount: inspect.incomingNeighbors.length,
    appliedRenames: finalResult?.passed ? finalResult.appliedRenames.length : 0,
    appliedComments: finalResult?.passed ? finalResult.appliedComments : 0,
    rejectedAttempts,
    attempts,
    checkedInstructions: finalResult?.checkedInstructions ?? 0,
    ...(errorMsg ? { error: errorMsg } : {}),
    worker: toWorkerSummary(outcome),
    ...(finalResult
      ? {
        finalVerify: {
          passed: finalResult.passed,
          validationErrors: finalResult.validationErrors,
          compileErrors: finalResult.compileErrors,
          ilDiffs: finalResult.ilDiffs.slice(0, 10),
        },
      }
      : {}),
  };
}

async function computeUnifiedDiff(originalPath: string, polishedPath: string): Promise<string> {
  const cmd = new Deno.Command("diff", {
    args: ["-u", originalPath, polishedPath],
    stdin: "null",
    stdout: "piped",
    stderr: "piped",
  });
  const out = await cmd.output();
  // diff exits 0 (identical) or 1 (differences found); exit >= 2 indicates an execution error.
  if (out.code > 1) {
    const stderr = new TextDecoder().decode(out.stderr).trim();
    throw new Error(`diff -u failed (exit ${out.code})${stderr ? `: ${stderr}` : ""}`);
  }
  return new TextDecoder().decode(out.stdout);
}
