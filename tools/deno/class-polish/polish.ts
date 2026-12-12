import type { Logger } from "@std/log";
import { basename, dirname, join, resolve } from "@std/path";
import { runWithSlots, Semaphore } from "../lib/concurrency.ts";
import {
  emptyMetrics,
  loadAgentFiles,
  makeBatchId,
  type OpenCodeServerHandle,
  prepareOpenCodeBatch,
  redactSecrets,
  renderTemplate,
  runWorker,
  startOpenCodeServer,
  type WorkerMetrics,
} from "../lib/opencode.ts";
import { assertFileExists, assertFileWithin, createExclusiveDir, sanitizeName, writeNewText } from "../lib/paths.ts";
import { buildPolishServerConfig, type PolishSlotConfigSpec } from "./agent.ts";
import type { ClassPolishConfig } from "./config.ts";
import { type PolishMcpSlotHandle, startPolishMcpServer, type VerificationAttempt } from "./mcp_server.ts";
import { applyAndVerifyPlan, type ApplyResult, type InspectResult, inspectTarget, scanProject } from "./sfm_polish.ts";

export type PolishTaskStatus = "passed" | "verify-failed" | "infra-failed" | "not-run";

export interface PolishTaskResult {
  index: number;
  relativePath: string;
  primaryType: string;
  directory: string;
  status: PolishTaskStatus;
  finishedAt: string;
  durationMs: number;
  uninformativeCandidates: number;
  neighborCount: number;
  incomingNeighborCount: number;
  appliedRenames: number;
  appliedComments: number;
  rejectedAttempts: number;
  attempts: VerificationAttempt[];
  checkedInstructions: number;
  error?: string;
  worker: {
    started: boolean;
    exitCode: number | null;
    timedOut: boolean;
    aborted: boolean;
    error?: string;
    steps: number;
    toolCalls: number;
    tokens: WorkerMetrics["tokens"];
    cost: number;
    eventErrors?: string[];
  };
  finalVerify?: {
    passed: boolean;
    validationErrors: string[];
    compileErrors: string[];
    ilDiffs: ApplyResult["ilDiffs"];
  };
}

export interface PolishBatchSummary {
  schemaVersion: 1;
  batchId: string;
  assembly: string;
  batchDirectory: string;
  status: "passed" | "failed" | "aborted";
  startedAt: string;
  finishedAt: string;
  durationMs: number;
  model: string;
  concurrency: number;
  verifyConcurrency: number;
  steps: number;
  counts: {
    passed: number;
    verifyFailed: number;
    infraFailed: number;
    notRun: number;
  };
  totals: {
    uninformativeCandidates: number;
    appliedRenames: number;
    appliedComments: number;
    rejectedAttempts: number;
    tokens: WorkerMetrics["tokens"];
    cost: number;
  };
  tasks: PolishTaskResult[];
}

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
  signal?: AbortSignal;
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
  await Promise.all([
    assertFileExists(config.project),
    assertFileExists(config.sfmToolsDll),
  ]);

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
    const scan = await scanProject(config.sfmToolsDll, config.project, 0, signal);
    relativeFiles = scan.entries.map((entry) => entry.relativePath).sort();
    logger.info(`Discovered ${relativeFiles.length} file(s) (${scan.filesWithUninformative} with uninformative names)`);
  } else {
    relativeFiles = config.files;
  }

  if (relativeFiles.length === 0) {
    throw new Error("No target C# files to polish");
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

  await Deno.mkdir(config.tempRoot, { recursive: true });
  const privateRoot = await Deno.realPath(
    await Deno.makeTempDir({ dir: config.tempRoot, prefix: "class-polish-" }),
  );

  const slotCount = Math.min(config.concurrency, targets.length);
  const verifySemaphore = new Semaphore(config.verifyConcurrency);

  try {
    const preflightPlanPath = join(privateRoot, "preflight-plan.json");
    await writeNewText(preflightPlanPath, emptyPlanJson);
    logger.info(`Running baseline compile preflight on ${assembly}...`);
    const preflight = await applyAndVerifyPlan({
      sfmToolsDll: config.sfmToolsDll,
      projectPath: config.project,
      targetPath: targets[0].targetPath,
      planPath: preflightPlanPath,
      forbidNonPrivateParams: config.forbidNonPrivateParams,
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

    const serverWorkDir = await createExclusiveDir(privateRoot, "work");
    const serverRuntimeDir = await createExclusiveDir(privateRoot, "server-runtime");

    await using mcpServer = startPolishMcpServer({
      sfmToolsDll: config.sfmToolsDll,
      projectPath: config.project,
      assembly,
      forbidNonPrivateParams: config.forbidNonPrivateParams,
      slotCount,
      verifySemaphore,
      signal,
    });

    const slots: PolishSlotRuntime[] = await Promise.all(
      mcpServer.slots.map(async (mcpSlot) => {
        const slotName = `slot-${mcpSlot.index}`;
        const slotDir = await createExclusiveDir(serverWorkDir, slotName);
        const clientRuntimeDir = await createExclusiveDir(privateRoot, `${slotName}-runtime`);
        const planRelPath = `${slotName}/plan.json`;
        const planPath = join(slotDir, "plan.json");
        await writeNewText(planPath, emptyPlanJson);
        const mcpServerName = `polish_${mcpSlot.index}`;
        return {
          index: mcpSlot.index,
          agentName: `${agentFiles.agent.name}-${mcpSlot.index}`,
          mcpServerName,
          verifyToolName: `${mcpServerName}_verify_plan`,
          planRelPath,
          planPath,
          polishedTempPath: join(privateRoot, `${slotName}-Polished.cs`),
          clientRuntimeDir,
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
      ...slots.map((s) => (s.connection.headers.Authorization ?? "").replace(/^Bearer\s+/i, "")),
    ];

    logger.info(
      `Starting shared OpenCode server for ${slotCount} slot(s) (verifyConcurrency=${config.verifyConcurrency})...`,
    );
    await using openCodeServer = await startOpenCodeServer({
      opencode: config.opencode,
      workDir: serverWorkDir,
      runtimeDir: serverRuntimeDir,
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

    const results = new Array<PolishTaskResult>(targets.length);
    const taskCtx: PolishTaskContext = {
      config,
      hostEnv,
      logger,
      signal,
      promptTemplate: agentFiles.prompt,
      serverWorkDir,
      batchDirectory,
      openCodeServer,
      verifySemaphore,
      allSecrets,
      redactionSecrets: [...allSecrets, openCodeServer.password],
    };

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
    });

    const summary = buildPolishSummary({
      config,
      assembly,
      batchId,
      batchDirectory,
      startedMs,
      startedAt,
      aborted: Boolean(signal?.aborted),
      results,
    });
    await writeNewText(join(batchDirectory, "summary.json"), JSON.stringify(summary, null, 2) + "\n");
    return summary;
  } finally {
    try {
      await Deno.remove(privateRoot, { recursive: true });
    } catch {
      // Ignore cleanup errors
    }
  }
}

async function runPolishTask(
  ctx: PolishTaskContext,
  task: PolishTarget,
  slot: PolishSlotRuntime,
  mcpSlot: PolishMcpSlotHandle,
): Promise<PolishTaskResult> {
  const { config, signal, verifySemaphore, redactionSecrets } = ctx;
  const fallbackType = basename(task.relativePath, ".cs");
  if (signal?.aborted) {
    return buildNotRunResult(task.index, task.relativePath, fallbackType, task.id);
  }

  let outputDir: string;
  const taskStart = Date.now();
  let inspect: InspectResult;
  try {
    outputDir = await createExclusiveDir(ctx.batchDirectory, task.id);
    inspect = await verifySemaphore.run(
      () =>
        inspectTarget(
          config.sfmToolsDll,
          config.project,
          task.targetPath,
          config.maxIncomingNeighbors,
          signal,
        ),
      signal,
    );
    await writeNewText(join(outputDir, "inspect.json"), JSON.stringify(inspect, null, 2) + "\n");
    await Deno.writeTextFile(slot.planPath, emptyPlanJson);
  } catch (error) {
    const durationMs = Date.now() - taskStart;
    const message = redactSecrets(String(error), redactionSecrets);
    const m = emptyMetrics();
    return {
      index: task.index,
      relativePath: task.relativePath,
      primaryType: fallbackType,
      directory: task.id,
      status: signal?.aborted ? "not-run" : "infra-failed",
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
      worker: {
        started: false,
        exitCode: null,
        timedOut: false,
        aborted: Boolean(signal?.aborted),
        steps: m.steps,
        toolCalls: m.toolCalls,
        tokens: m.tokens,
        cost: m.cost,
      },
    };
  }

  try {
    await Deno.remove(slot.polishedTempPath);
  } catch {
    // Ignore if not present
  }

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

  let outcome;
  let attempts: VerificationAttempt[];
  try {
    outcome = await runWorker({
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
    });
  } finally {
    attempts = mcpSlot.unbindTask();
  }

  let infraError: string | undefined;
  const recordInfraError = (context: string, error: unknown): void => {
    const message = `${context}: ${redactSecrets(String(error), redactionSecrets)}`;
    infraError = infraError ? `${infraError}; ${message}` : message;
  };

  const savedPlanPath = join(outputDir, "plan.json");
  let planSaved = false;
  try {
    await Promise.all([
      writeNewText(join(outputDir, "stdout.jsonl"), outcome.stdout),
      writeNewText(join(outputDir, "stderr.log"), outcome.stderr),
      writeNewText(join(outputDir, "prompt.md"), prompt),
    ]);

    let planText = emptyPlanJson;
    try {
      planText = await Deno.readTextFile(slot.planPath);
    } catch {
      // Keep empty plan
    }
    await writeNewText(savedPlanPath, planText);
    planSaved = true;
  } catch (error) {
    recordInfraError("Failed to persist worker artifacts", error);
  }

  // Authoritative final apply + IL verification against the saved snapshot
  let finalResult: ApplyResult | undefined;
  const shouldVerify = planSaved && outcome.started && !outcome.aborted && !signal?.aborted &&
    (outcome.exitCode === 0 || outcome.timedOut || outcome.metrics.steps > 0);
  if (shouldVerify) {
    const finalPolishedPath = join(outputDir, "Polished.cs");
    try {
      finalResult = await verifySemaphore.run(
        () =>
          applyAndVerifyPlan({
            sfmToolsDll: config.sfmToolsDll,
            projectPath: config.project,
            targetPath: task.targetPath,
            planPath: savedPlanPath,
            outputPath: finalPolishedPath,
            forbidNonPrivateParams: config.forbidNonPrivateParams,
            signal,
          }),
        signal,
      );
      await writeNewText(join(outputDir, "verify.json"), JSON.stringify(finalResult, null, 2) + "\n");
    } catch (error) {
      if (!signal?.aborted) {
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
  const abortedOutcome = signal?.aborted && !finalResult ? { ...outcome, aborted: true } : outcome;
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
    worker: {
      started: outcome.started,
      exitCode: outcome.exitCode,
      timedOut: outcome.timedOut,
      aborted: outcome.aborted,
      ...(outcome.error ? { error: outcome.error } : {}),
      steps: outcome.metrics.steps,
      toolCalls: outcome.metrics.toolCalls,
      tokens: outcome.metrics.tokens,
      cost: outcome.metrics.cost,
      ...(outcome.metrics.errors.length > 0 ? { eventErrors: outcome.metrics.errors } : {}),
    },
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

function buildPolishSummary(options: {
  config: ClassPolishConfig;
  assembly: string;
  batchId: string;
  batchDirectory: string;
  startedMs: number;
  startedAt: string;
  aborted: boolean;
  results: PolishTaskResult[];
}): PolishBatchSummary {
  const { config, results } = options;
  const finishedMs = Date.now();
  const counts = {
    passed: results.filter((r) => r.status === "passed").length,
    verifyFailed: results.filter((r) => r.status === "verify-failed").length,
    infraFailed: results.filter((r) => r.status === "infra-failed").length,
    notRun: results.filter((r) => r.status === "not-run").length,
  };

  return {
    schemaVersion: 1,
    batchId: options.batchId,
    assembly: options.assembly,
    batchDirectory: options.batchDirectory,
    status: options.aborted ? "aborted" : counts.passed === results.length ? "passed" : "failed",
    startedAt: options.startedAt,
    finishedAt: new Date(finishedMs).toISOString(),
    durationMs: finishedMs - options.startedMs,
    model: config.model,
    concurrency: config.concurrency,
    verifyConcurrency: config.verifyConcurrency,
    steps: config.steps,
    counts,
    totals: {
      uninformativeCandidates: results.reduce((s, r) => s + r.uninformativeCandidates, 0),
      appliedRenames: results.reduce((s, r) => s + r.appliedRenames, 0),
      appliedComments: results.reduce((s, r) => s + r.appliedComments, 0),
      rejectedAttempts: results.reduce((s, r) => s + r.rejectedAttempts, 0),
      tokens: {
        input: results.reduce((s, r) => s + r.worker.tokens.input, 0),
        output: results.reduce((s, r) => s + r.worker.tokens.output, 0),
        reasoning: results.reduce((s, r) => s + r.worker.tokens.reasoning, 0),
        cacheRead: results.reduce((s, r) => s + r.worker.tokens.cacheRead, 0),
      },
      cost: results.reduce((s, r) => s + r.worker.cost, 0),
    },
    tasks: results,
  };
}

export function renderPolishPrompt(
  template: string,
  relativePath: string,
  targetPath: string,
  inspect: InspectResult,
  slot: { planFile: string; verifyTool: string } = { planFile: "plan.json", verifyTool: "polish_0_verify_plan" },
): string {
  return renderTemplate(template, {
    relativePath,
    targetFile: targetPath,
    types: inspect.types.join(", "),
    planFile: slot.planFile,
    verifyTool: slot.verifyTool,
    uninformativeCount: String(inspect.uninformativeCount),
    symbolTable: formatSymbolTable(inspect),
    neighborList: formatNeighborList(inspect),
    incomingNeighborList: formatIncomingNeighborList(inspect),
  });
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

export function formatSymbolTable(inspect: InspectResult): string {
  const candidates = inspect.symbols.filter((s) => s.isUninformative);
  if (candidates.length === 0) {
    return "(none — no uninformative locals/parameters; add high-signal <summary> comments or leave an empty plan if self-explanatory)";
  }
  const lines = [
    "| line | type | method | parameterTypes | kind | old | symbolType | renameAllowed |",
    "| ---: | --- | --- | --- | --- | --- | --- | --- |",
  ];
  for (const s of candidates) {
    const params = JSON.stringify(s.parameterTypes);
    const allowed = s.renameAllowed ? "true" : `false (${s.disallowReason ?? "blocked"})`;
    lines.push(
      `| ${s.line} | ${s.type} | ${s.method} | ${params} | ${s.kind} | \`${s.name}\` | \`${s.symbolType}\` | ${allowed} |`,
    );
  }
  return lines.join("\n");
}

export function formatNeighborList(inspect: InspectResult): string {
  const neighbors = inspect.neighbors.filter((n) => n.fullType !== "Sfm.ReconstructionAttribute");
  if (neighbors.length === 0) return "(none)";
  return neighbors.map((n) => `- \`${n.fullType}\` → \`${n.absolutePath}\``).join("\n");
}

export function formatIncomingNeighborList(inspect: InspectResult): string {
  if (inspect.incomingNeighbors.length === 0) return "(none)";
  return inspect.incomingNeighbors
    .map((n) =>
      `- \`${n.fullType}\` (${n.referenceCount} ref${n.referenceCount === 1 ? "" : "s"}) → \`${n.absolutePath}\``
    )
    .join("\n");
}

export function classifyPolishTask(
  outcome: {
    started: boolean;
    exitCode: number | null;
    timedOut: boolean;
    aborted: boolean;
    error?: string;
  },
  finalResult: { passed: boolean } | undefined,
  verifyError: string | undefined,
): { status: PolishTaskStatus; error?: string } {
  let error = outcome.error ?? verifyError;
  if (outcome.aborted) {
    return { status: "not-run", ...(error ? { error } : {}) };
  }
  if (verifyError || !outcome.started || outcome.timedOut || outcome.exitCode !== 0) {
    return { status: "infra-failed", ...(error ? { error } : {}) };
  }
  if (finalResult?.passed) {
    return { status: "passed", ...(error ? { error } : {}) };
  }
  error ??= "Final IL verification failed";
  return { status: "verify-failed", error };
}

function buildNotRunResult(
  index: number,
  relativePath: string,
  primaryType: string,
  directory: string,
): PolishTaskResult {
  const m = emptyMetrics();
  return {
    index,
    relativePath,
    primaryType,
    directory,
    status: "not-run",
    finishedAt: new Date().toISOString(),
    durationMs: 0,
    uninformativeCandidates: 0,
    neighborCount: 0,
    incomingNeighborCount: 0,
    appliedRenames: 0,
    appliedComments: 0,
    rejectedAttempts: 0,
    attempts: [],
    checkedInstructions: 0,
    worker: {
      started: false,
      exitCode: null,
      timedOut: false,
      aborted: true,
      steps: m.steps,
      toolCalls: m.toolCalls,
      tokens: m.tokens,
      cost: m.cost,
    },
  };
}
