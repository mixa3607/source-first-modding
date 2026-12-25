import type { Logger } from "@std/log";
import { basename, dirname, extname, join } from "@std/path";
import { runWithSlots, Semaphore } from "../lib/concurrency.ts";
import {
  createOpenCodeBatchWorkspace,
  createProviderAbortController,
  emptyWorkerSummary,
  extractBearerSecret,
  makeBatchId,
  prepareOpenCodeBatch,
  toWorkerSummary,
  type WorkerSummary,
  writeWorkerLogs,
} from "../lib/opencode/batch.ts";
import { loadAgentFiles, renderTemplate } from "../lib/opencode/config.ts";
import { runWorkerSafe, startOpenCodeServer } from "../lib/opencode/process.ts";
import { writeTextAtomic } from "../lib/paths.ts";
import { prepareComputeBundle } from "./compute_context.ts";
import type { ShaderReconstructConfig } from "./config.ts";
import { buildCSharpShaderRefIndex, prepareShaderBundle } from "./context.ts";
import { startShaderCheckMcpServer } from "./mcp_server.ts";
import {
  buildComputeMetaContent,
  deriveComputeGuid,
  findProjectComputeTarget,
  findProjectShaderTarget,
  readStaleComputeIfPresent,
  readStaleShaderIfPresent,
  writeComputeOverride,
  writeShaderOverride,
} from "./overrides.ts";
import {
  checkCompute,
  checkShader,
  type ComputeCheckResult,
  extractComputes,
  extractShaders,
  formatCheckReport,
  formatComputeCheckReport,
  type ProjectComputeInfo,
  type ProjectShaderInfo,
  rebindComputes,
  scanComputes,
  scanProjectShaders,
  type ShaderCheckResult,
} from "./sfm_shader.ts";
import {
  bindSlotToBundle,
  buildBatchOpenCodeConfig,
  createReusableSlots,
  type ReusableSlot,
  unbindSlot,
} from "./slots.ts";
import type { PreparedBundle, PreparedComputeBundle, PreparedShaderBundle } from "./types.ts";

export interface ShaderItemSummary {
  shader: string;
  slug: string;
  architecture: string;
  status: "passed" | "failed" | "skipped";
  reason?: string;
  lines: number;
  checkCalls: number;
  inspectCalls: number;
  includeReads: number;
  notesCount: number;
  durationMs: number;
  outputShaderPath?: string;
  overrideShaderPath?: string;
  overrideSidecarPath?: string;
  projectShaderPath?: string;
  worker?: WorkerSummary;
  finalCheck?: ShaderCheckResult;
  finalComputeCheck?: ComputeCheckResult;
}

export interface ShaderReconstructBatchSummary {
  batchId: string;
  batchDirectory: string;
  model: string;
  status: "passed" | "failed";
  durationMs: number;
  counts: {
    total: number;
    passed: number;
    failed: number;
    skipped: number;
  };
  items: ShaderItemSummary[];
}

async function applyVerifiedShaderOutputs(options: {
  config: ShaderReconstructConfig;
  batchId: string;
  bundle: PreparedShaderBundle;
  shaderText: string;
  projectShaders: readonly ProjectShaderInfo[];
  logger: Logger;
}): Promise<{
  overrideShaderPath?: string;
  overrideSidecarPath?: string;
  projectShaderPath?: string;
}> {
  const { config, batchId, bundle, shaderText, projectShaders, logger } = options;
  const matchedProject = findProjectShaderTarget(projectShaders, {
    guid: bundle.guid,
    assetPath: bundle.assetPath,
    shaderName: bundle.shaderName,
  });

  let overrideShaderPath: string | undefined;
  let overrideSidecarPath: string | undefined;
  if (config.writeToOverrides) {
    const written = await writeShaderOverride({
      overridesDir: config.overridesDir,
      slug: bundle.slug,
      shaderText,
      sidecar: {
        shaderName: bundle.shaderName,
        slug: bundle.slug,
        guid: matchedProject?.guid ?? bundle.guid,
        assetPath: matchedProject?.assetPath ?? bundle.assetPath,
        sourceSha256: bundle.sourceSha256,
        model: config.model,
        run: batchId,
        verifiedAt: new Date().toISOString(),
      },
    });
    overrideShaderPath = written.shaderPath;
    overrideSidecarPath = written.sidecarPath;
    logger.info(`  -> wrote override + sidecar: ${written.shaderPath}`);
  }

  let projectShaderPath: string | undefined;
  if (config.writeToProject && config.unityProjectDir) {
    if (matchedProject) {
      await writeTextAtomic(matchedProject.fullPath, shaderText);
      projectShaderPath = matchedProject.fullPath;
      logger.info(`  -> wrote verified shader in-place (meta preserved): ${matchedProject.fullPath}`);
    } else {
      logger.warn(
        `  -> writeToProject enabled, but '${bundle.shaderName}' not found (or ambiguous) under ${config.unityProjectDir}/Assets`,
      );
    }
  }

  return { overrideShaderPath, overrideSidecarPath, projectShaderPath };
}

async function applyVerifiedComputeOutputs(options: {
  config: ShaderReconstructConfig;
  batchId: string;
  bundle: PreparedComputeBundle;
  computeText: string;
  projectComputes: readonly ProjectComputeInfo[];
  logger: Logger;
  signal?: AbortSignal;
}): Promise<{
  overrideShaderPath?: string;
  overrideSidecarPath?: string;
  projectShaderPath?: string;
}> {
  const { config, batchId, bundle, computeText, projectComputes, logger, signal } = options;
  const matchedProject = findProjectComputeTarget(projectComputes, {
    guid: bundle.guid,
    assetPath: bundle.assetPath,
    computeName: bundle.shaderName,
  });
  const effectiveGuid = matchedProject?.guid ?? bundle.guid;
  const computeGuid = await deriveComputeGuid(effectiveGuid ?? bundle.slug);

  let overrideShaderPath: string | undefined;
  let overrideSidecarPath: string | undefined;
  if (config.writeToOverrides) {
    const written = await writeComputeOverride({
      overridesDir: config.computesOverridesDir,
      slug: bundle.slug,
      computeText,
      sidecar: {
        computeName: bundle.shaderName,
        slug: bundle.slug,
        guid: effectiveGuid,
        assetPath: matchedProject?.assetPath ?? bundle.assetPath,
        computeGuid,
        sourceSha256: bundle.sourceSha256,
        model: config.model,
        run: batchId,
        verifiedAt: new Date().toISOString(),
      },
    });
    overrideShaderPath = written.computePath;
    overrideSidecarPath = written.sidecarPath;
    logger.info(`  -> wrote compute override + sidecar: ${written.computePath}`);
  }

  let projectShaderPath: string | undefined;
  if (config.writeToProject && config.unityProjectDir) {
    if (matchedProject) {
      if (!matchedProject.isDummy) {
        await writeTextAtomic(matchedProject.fullPath, computeText);
        projectShaderPath = matchedProject.fullPath;
        logger.info(`  -> updated existing .compute in-place: ${matchedProject.fullPath}`);
      } else {
        const targetDir = dirname(matchedProject.fullPath);
        const stem = basename(matchedProject.fullPath, extname(matchedProject.fullPath));
        const computeDest = join(targetDir, `${stem}.compute`);
        const metaDest = `${computeDest}.meta`;
        await writeTextAtomic(computeDest, computeText);
        await writeTextAtomic(metaDest, buildComputeMetaContent(computeGuid));
        const rebindRes = await rebindComputes({
          repoRoot: config.repoRoot,
          projectDir: config.unityProjectDir,
          dummyComputeDirs: [targetDir],
          signal,
        });
        projectShaderPath = computeDest;
        logger.info(
          `  -> wrote verified .compute + .meta and rebound (${rebindRes.computesRemapped} refs, ${rebindRes.dummyFilesRemoved} dummy removed): ${computeDest}`,
        );
      }
    } else {
      logger.warn(
        `  -> writeToProject enabled, but compute '${bundle.shaderName}' not found (or ambiguous) under ${config.unityProjectDir}/Assets`,
      );
    }
  }

  return { overrideShaderPath, overrideSidecarPath, projectShaderPath };
}

async function processBundleOnSlot(options: {
  slot: ReusableSlot;
  bundle: PreparedBundle;
  config: ShaderReconstructConfig;
  batchId: string;
  promptTemplate: string;
  batchDir: string;
  extractedDir: string;
  outDir: string;
  projectShaders: readonly ProjectShaderInfo[];
  projectComputes: readonly ProjectComputeInfo[];
  verifySemaphore: Semaphore;
  server: Awaited<ReturnType<typeof startOpenCodeServer>>;
  hostEnv: Record<string, string>;
  secrets: string[];
  providerAbort: ReturnType<typeof createProviderAbortController>;
  logger: Logger;
  signal?: AbortSignal;
}): Promise<ShaderItemSummary> {
  const { slot, bundle, config, logger } = options;
  const t0 = performance.now();
  const isAborted = (): boolean => options.providerAbort.signal.aborted || Boolean(options.signal?.aborted);
  const ext = bundle.kind === "compute" ? ".compute" : ".shader";

  if (isAborted()) {
    const reason = options.providerAbort.reason ?? "Batch aborted before shader started";
    return {
      shader: bundle.shaderName,
      slug: bundle.slug,
      architecture: bundle.architecture,
      status: "failed",
      reason,
      lines: 0,
      checkCalls: 0,
      inspectCalls: 0,
      includeReads: 0,
      notesCount: 0,
      durationMs: 0,
      worker: emptyWorkerSummary({ aborted: true, error: reason }),
    };
  }

  const task = await bindSlotToBundle({
    slot,
    bundle,
    batchDir: options.batchDir,
    extractedDir: options.extractedDir,
  });

  try {
    logger.info(
      `[START] ${bundle.shaderName} (${bundle.architecture}, ${bundle.contractVariantCount} ${
        bundle.kind === "compute" ? "kernels" : "variants"
      }, slot=${slot.index})`,
    );

    const prompt = renderTemplate(options.promptTemplate, { shaderName: bundle.shaderName });
    const outcome = await runWorkerSafe({
      opencode: config.opencode,
      agentName: slot.agentName,
      model: config.model,
      workDir: slot.slotDir,
      runtimeDir: slot.runtimeDir,
      server: options.server,
      prompt,
      title: `${bundle.kind === "compute" ? "compute-reconstruct" : "shader-reconstruct"}:${bundle.slug}`,
      timeoutMs: config.timeoutMinutes * 60_000,
      hostEnv: options.hostEnv,
      secrets: options.secrets,
      signal: options.providerAbort.signal,
      onFatalProviderError: (reason) => options.providerAbort.onFatalProviderError(reason),
    });

    const workSubDir = join(options.batchDir, "work", bundle.slug);
    await writeWorkerLogs(workSubDir, outcome);

    let candText = "";
    try {
      candText = await Deno.readTextFile(task.candidatePath);
    } catch {
      candText = "";
    }
    const outFilePath = join(options.outDir, `${bundle.slug}${ext}`);
    if (candText) {
      await writeTextAtomic(outFilePath, candText);
    }

    const lines = candText ? candText.split("\n").length : 0;
    const workerSummary = toWorkerSummary(outcome);
    const workerOk = outcome.started && !isAborted() && !outcome.aborted && !outcome.timedOut &&
      !outcome.fatalProviderError && outcome.exitCode === 0 && candText.length > 0;

    if (!workerOk) {
      const durationMs = Math.round(performance.now() - t0);
      const reason = options.providerAbort.reason ??
        outcome.fatalProviderError ??
        (outcome.timedOut ? `Worker timed out after ${config.timeoutMinutes}m` : undefined) ??
        outcome.error ??
        (!candText ? "Candidate file is empty" : `Worker exited with code ${outcome.exitCode ?? "unknown"}`);
      logger.warn(`[FAIL] ${bundle.shaderName}: ${reason}`);
      return {
        shader: bundle.shaderName,
        slug: bundle.slug,
        architecture: bundle.architecture,
        status: "failed",
        reason,
        lines,
        checkCalls: task.checkCalls,
        inspectCalls: task.inspectCalls,
        includeReads: task.includeReads,
        notesCount: task.notesCount,
        durationMs,
        outputShaderPath: candText ? outFilePath : undefined,
        worker: workerSummary,
      };
    }

    let passed = false;
    let finalCheck: ShaderCheckResult | undefined;
    let finalComputeCheck: ComputeCheckResult | undefined;
    let overrideShaderPath: string | undefined;
    let overrideSidecarPath: string | undefined;
    let projectShaderPath: string | undefined;

    if (bundle.kind === "compute") {
      finalComputeCheck = await options.verifySemaphore.run(
        () =>
          checkCompute({
            repoRoot: config.repoRoot,
            contractPath: task.contractPath,
            computePath: outFilePath,
            unityDir: config.unityDir,
            projectDir: config.unityProjectDir,
            timeoutSeconds: config.checkTimeoutSeconds,
            signal: options.signal,
          }),
        options.signal,
      );
      passed = finalComputeCheck.passed;
      await writeTextAtomic(
        join(options.outDir, `${bundle.slug}.check.txt`),
        `${formatComputeCheckReport(finalComputeCheck)}\n`,
      );
      if (passed) {
        const applied = await applyVerifiedComputeOutputs({
          config,
          batchId: options.batchId,
          bundle,
          computeText: candText,
          projectComputes: options.projectComputes,
          logger,
          signal: options.signal,
        });
        overrideShaderPath = applied.overrideShaderPath;
        overrideSidecarPath = applied.overrideSidecarPath;
        projectShaderPath = applied.projectShaderPath;
      }
    } else {
      finalCheck = await options.verifySemaphore.run(
        () =>
          checkShader({
            repoRoot: config.repoRoot,
            contractPath: task.contractPath,
            shaderPath: outFilePath,
            unityDir: config.unityDir,
            projectDir: config.unityProjectDir,
            timeoutSeconds: config.checkTimeoutSeconds,
            signal: options.signal,
          }),
        options.signal,
      );
      passed = finalCheck.passed;
      await writeTextAtomic(
        join(options.outDir, `${bundle.slug}.check.txt`),
        `${formatCheckReport(finalCheck)}\n`,
      );
      if (passed) {
        const applied = await applyVerifiedShaderOutputs({
          config,
          batchId: options.batchId,
          bundle,
          shaderText: candText,
          projectShaders: options.projectShaders,
          logger,
        });
        overrideShaderPath = applied.overrideShaderPath;
        overrideSidecarPath = applied.overrideSidecarPath;
        projectShaderPath = applied.projectShaderPath;
      }
    }

    const durationMs = Math.round(performance.now() - t0);
    logger.info(
      `[${
        passed ? "PASS" : "FAIL"
      }] ${bundle.shaderName} | ${lines}L | steps=${outcome.metrics.steps} checks=${task.checkCalls} inspects=${task.inspectCalls} incReads=${task.includeReads} notes=${task.notesCount} | ${
        (durationMs / 1000).toFixed(1)
      }s`,
    );

    return {
      shader: bundle.shaderName,
      slug: bundle.slug,
      architecture: bundle.architecture,
      status: passed ? "passed" : "failed",
      lines,
      checkCalls: task.checkCalls,
      inspectCalls: task.inspectCalls,
      includeReads: task.includeReads,
      notesCount: task.notesCount,
      durationMs,
      outputShaderPath: outFilePath,
      overrideShaderPath,
      overrideSidecarPath,
      projectShaderPath,
      worker: workerSummary,
      finalCheck,
      finalComputeCheck,
    };
  } catch (error) {
    const durationMs = Math.round(performance.now() - t0);
    const reason = error instanceof Error ? error.message : String(error);
    logger.error(`[ERROR] ${bundle.shaderName}: ${reason}`);
    return {
      shader: bundle.shaderName,
      slug: bundle.slug,
      architecture: bundle.architecture,
      status: "failed",
      reason,
      lines: 0,
      checkCalls: task.checkCalls,
      inspectCalls: task.inspectCalls,
      includeReads: task.includeReads,
      notesCount: task.notesCount,
      durationMs,
    };
  } finally {
    await unbindSlot(slot);
  }
}

export async function runShaderReconstructBatch(
  config: ShaderReconstructConfig,
  hostEnv: Record<string, string>,
  logger: Logger,
  signal?: AbortSignal,
): Promise<ShaderReconstructBatchSummary> {
  const startedAt = performance.now();
  const batchId = makeBatchId();
  const batchDir = join(config.output, batchId);
  const extractedDir = join(batchDir, "extracted");
  const outDir = join(batchDir, config.kind === "compute" ? "computes" : "shaders");
  await Deno.mkdir(outDir, { recursive: true });

  const projectShaders: ProjectShaderInfo[] = [];
  const projectComputes: ProjectComputeInfo[] = [];
  const bundles: PreparedBundle[] = [];
  const items: ShaderItemSummary[] = [];

  if (config.kind === "compute") {
    const computeScan = config.unityProjectDir
      ? await scanComputes({
        repoRoot: config.repoRoot,
        projectDir: config.unityProjectDir,
        overridesDir: config.computesOverridesDir,
        signal,
      })
      : null;
    if (computeScan) projectComputes.push(...computeScan.computes);

    let targetExactNames = [...config.computes];
    const targetPrefixes = [...config.namePrefixes];
    let autoDiscoveredDummyGuids: string[] | undefined;
    const nonDummyGuids = new Set(
      projectComputes.filter((c) => !c.isDummy && c.guid).map((c) => c.guid!.toLowerCase()),
    );

    if (targetExactNames.length === 0 && targetPrefixes.length === 0) {
      const dummyList = projectComputes.filter((c) => c.isDummy);
      const dummyGuids = dummyList.filter((c) => c.guid).map((c) => c.guid!.toLowerCase());
      if (dummyGuids.length > 0 && dummyGuids.length === dummyList.length) {
        autoDiscoveredDummyGuids = dummyGuids;
      } else {
        targetExactNames = [...(computeScan?.dummyComputeNames ?? [])];
      }
      logger.info(
        `Auto-discovered ${dummyList.length} remaining dummy ComputeShader(s) under ${config.unityProjectDir}/Assets`,
      );
      if (dummyList.length === 0) {
        const emptySummary: ShaderReconstructBatchSummary = {
          batchId,
          batchDirectory: batchDir,
          model: config.model,
          status: "passed",
          durationMs: Math.round(performance.now() - startedAt),
          counts: { total: 0, passed: 0, failed: 0, skipped: 0 },
          items: [],
        };
        await writeTextAtomic(join(batchDir, "summary.json"), `${JSON.stringify(emptySummary, null, 2)}\n`);
        return emptySummary;
      }
    }

    logger.info(
      `Extracting compute shaders via Sfm.Tools (${
        [...targetPrefixes, ...targetExactNames, ...(autoDiscoveredDummyGuids ?? [])].join(", ")
      })...`,
    );
    const [extractResult, csRefIndex] = await Promise.all([
      extractComputes({
        repoRoot: config.repoRoot,
        unityDatabase: config.unityDatabase,
        exportedProjectDir: config.exportedProjectDir,
        outDir: extractedDir,
        exactNames: targetExactNames,
        namePrefixes: targetPrefixes,
        guids: autoDiscoveredDummyGuids,
        decompiler: config.decompiler,
        signal,
      }),
      buildCSharpShaderRefIndex(config.polishedCsDir),
    ]);

    const filteredComputes = autoDiscoveredDummyGuids
      ? extractResult.computes
      : extractResult.computes.filter((c) => !(c.guid && nonDummyGuids.has(c.guid.toLowerCase())));

    if (filteredComputes.length === 0) {
      throw new Error(
        `No compute shaders matched selection (computes=${JSON.stringify(targetExactNames)}, namePrefixes=${
          JSON.stringify(targetPrefixes)
        })`,
      );
    }

    for (const c of filteredComputes) {
      const previousComputeText = await readStaleComputeIfPresent(config.computesOverridesDir, c.slug);
      const bundle = await prepareComputeBundle({
        extractedComputeDir: join(extractedDir, c.slug),
        slug: c.slug,
        csRefIndex,
        previousComputeText,
      });
      const workSubDir = join(batchDir, "work", c.slug);
      await Deno.mkdir(workSubDir, { recursive: true });
      await Deno.writeTextFile(join(workSubDir, "scaffold.compute"), bundle.scaffoldText);
      await Deno.writeTextFile(join(workSubDir, "context.md"), bundle.contextMarkdown);
      await Deno.writeTextFile(join(workSubDir, "contract.json"), `${JSON.stringify(bundle.contract, null, 2)}\n`);

      if (bundle.contractVariantCount === 0) {
        logger.error(`[FAIL] ${bundle.shaderName}: 0 extractable cs_5_0 DXBC kernels produced`);
        items.push({
          shader: bundle.shaderName,
          slug: bundle.slug,
          architecture: bundle.architecture,
          status: "failed",
          reason: "No extractable DXBC kernels produced",
          lines: 0,
          checkCalls: 0,
          inspectCalls: 0,
          includeReads: 0,
          notesCount: 0,
          durationMs: 0,
        });
        continue;
      }

      bundles.push(bundle);
    }
  } else {
    const projectScan = config.unityProjectDir
      ? await scanProjectShaders({
        repoRoot: config.repoRoot,
        projectDir: config.unityProjectDir,
        overridesDir: config.overridesDir,
        signal,
      })
      : null;
    if (projectScan) projectShaders.push(...projectScan.shaders);

    let targetExactNames = [...config.shaders];
    const targetPrefixes = [...config.namePrefixes];
    let autoDiscoveredDummyGuids: string[] | undefined;
    const isAutoDiscover = targetExactNames.length === 0 && targetPrefixes.length === 0;
    const nonDummyGuids = new Set(
      projectShaders.filter((s) => !s.isDummy && s.guid).map((s) => s.guid!.toLowerCase()),
    );

    if (isAutoDiscover) {
      const dummyEntries = projectShaders.filter((s) => s.isDummy);
      const dummyGuids = dummyEntries.filter((s) => s.guid).map((s) => s.guid!.toLowerCase());
      if (dummyGuids.length > 0 && dummyGuids.length === dummyEntries.length) {
        autoDiscoveredDummyGuids = dummyGuids;
      } else {
        targetExactNames = [...(projectScan?.dummyShaderNames ?? [])];
      }
      logger.info(
        `Auto-discovered ${dummyEntries.length} remaining DummyShader(s) under ${config.unityProjectDir}/Assets`,
      );
      if (dummyEntries.length === 0) {
        const emptySummary: ShaderReconstructBatchSummary = {
          batchId,
          batchDirectory: batchDir,
          model: config.model,
          status: "passed",
          durationMs: Math.round(performance.now() - startedAt),
          counts: { total: 0, passed: 0, failed: 0, skipped: 0 },
          items: [],
        };
        await writeTextAtomic(join(batchDir, "summary.json"), `${JSON.stringify(emptySummary, null, 2)}\n`);
        return emptySummary;
      }
    }

    const selectionDesc = [...targetPrefixes, ...targetExactNames, ...(autoDiscoveredDummyGuids ?? [])].join(", ");
    logger.info(`Extracting shaders via Sfm.Tools (${selectionDesc})...`);
    const [extractResult, csRefIndex] = await Promise.all([
      extractShaders({
        repoRoot: config.repoRoot,
        unityDatabase: config.unityDatabase,
        primaryRoot: config.primaryRoot,
        outDir: extractedDir,
        namePrefixes: targetPrefixes,
        exactNames: targetExactNames,
        guids: autoDiscoveredDummyGuids,
        decompiler: config.decompiler,
        signal,
      }),
      buildCSharpShaderRefIndex(config.polishedCsDir),
    ]);

    // When auto-discovering dummies, skip any sibling duplicate whose GUID is already recovered (!isDummy).
    const filteredShaders = isAutoDiscover
      ? extractResult.shaders.filter((s) => !(s.guid && nonDummyGuids.has(s.guid.toLowerCase())))
      : extractResult.shaders;

    if (filteredShaders.length === 0) {
      throw new Error(
        `No shaders matched selection (shaders=${JSON.stringify(targetExactNames)}, namePrefixes=${
          JSON.stringify(targetPrefixes)
        })`,
      );
    }

    for (const s of filteredShaders) {
      const previousShaderText = await readStaleShaderIfPresent(config.overridesDir, s.slug);
      const bundle = await prepareShaderBundle({
        extractedShaderDir: join(extractedDir, s.slug),
        slug: s.slug,
        csRefIndex,
        previousShaderText,
      });
      const workSubDir = join(batchDir, "work", s.slug);
      await Deno.mkdir(workSubDir, { recursive: true });
      await Deno.writeTextFile(join(workSubDir, "scaffold.shader"), bundle.scaffoldText);
      await Deno.writeTextFile(join(workSubDir, "context.md"), bundle.contextMarkdown);
      await Deno.writeTextFile(join(workSubDir, "contract.json"), `${JSON.stringify(bundle.contract, null, 2)}\n`);

      if (bundle.contractVariantCount === 0) {
        if (bundle.architecture === "usepass-wrapper") {
          const outPath = join(outDir, `${s.slug}.shader`);
          await writeTextAtomic(outPath, bundle.scaffoldText);
          const applied = await applyVerifiedShaderOutputs({
            config,
            batchId,
            bundle,
            shaderText: bundle.scaffoldText,
            projectShaders,
            logger,
          });
          items.push({
            shader: bundle.shaderName,
            slug: bundle.slug,
            architecture: bundle.architecture,
            status: "skipped",
            reason: "UsePass-only wrapper (scaffold emitted verbatim)",
            lines: bundle.scaffoldText.split("\n").length,
            checkCalls: 0,
            inspectCalls: 0,
            includeReads: 0,
            notesCount: 0,
            durationMs: 0,
            outputShaderPath: outPath,
            overrideShaderPath: applied.overrideShaderPath,
            overrideSidecarPath: applied.overrideSidecarPath,
            projectShaderPath: applied.projectShaderPath,
          });
        } else {
          logger.error(
            `[FAIL] ${bundle.shaderName}: 0 extractable DXBC variants produced for '${bundle.architecture}' shader`,
          );
          items.push({
            shader: bundle.shaderName,
            slug: bundle.slug,
            architecture: bundle.architecture,
            status: "failed",
            reason: "No extractable DXBC variants produced for normal pass(es)",
            lines: 0,
            checkCalls: 0,
            inspectCalls: 0,
            includeReads: 0,
            notesCount: 0,
            durationMs: 0,
          });
        }
        continue;
      }

      bundles.push(bundle);
    }
  }

  let batchAborted = false;
  if (bundles.length > 0) {
    const { credentials, secrets } = await prepareOpenCodeBatch({
      opencode: config.opencode,
      model: config.model,
      providers: config.providers,
      env: config.env,
      hostEnv,
    });
    const activeAgentDir = config.kind === "compute" ? config.computeAgentDir : config.agentDir;
    const agentFiles = await loadAgentFiles(activeAgentDir);

    const slotCount = Math.min(config.concurrency, bundles.length);
    const verifySemaphore = new Semaphore(config.verifyConcurrency);
    const providerAbort = createProviderAbortController(signal, (reason) => {
      logger.error(`Aborting remaining items due to fatal error: ${reason}`);
    });

    await using workspace = await createOpenCodeBatchWorkspace({
      tempRoot: config.tempRoot,
      prefix: `sfm-${config.kind}-reconstruct-${batchId}-`,
      slotCount,
      onCleanupError: (err, root) => logger.warn(`Failed to remove temp workspace ${root}: ${String(err)}`),
    });
    const { slots, mcpEntries, mcpTokens } = await createReusableSlots(workspace, config.kind);
    await using mcpServer = await startShaderCheckMcpServer({
      repoRoot: config.repoRoot,
      kind: config.kind,
      unityDir: config.unityDir,
      unityProjectDir: config.unityProjectDir,
      decompiler: config.decompiler,
      checkTimeoutSeconds: config.checkTimeoutSeconds,
      verifySemaphore,
      entries: mcpEntries,
      signal: providerAbort.signal,
    });

    const allSecrets = [
      ...secrets,
      ...Array.from(
        mcpTokens.values(),
        (auth) => extractBearerSecret({ url: mcpServer.url, headers: { Authorization: auth } }),
      ),
    ];

    const ocConfig = buildBatchOpenCodeConfig({
      config,
      agentFiles,
      slots,
      mcpUrl: mcpServer.url,
      mcpTokens,
    });

    await using server = await startOpenCodeServer({
      opencode: config.opencode,
      workDir: workspace.serverWorkDir,
      runtimeDir: workspace.serverRuntimeDir,
      config: ocConfig,
      credentials,
      hostEnv,
      secrets: allSecrets,
      signal: providerAbort.signal,
      onUnexpectedExit: (code, detail) => {
        const reason = `opencode serve exited unexpectedly (code=${code}): ${detail}`;
        providerAbort.onFatalProviderError(reason);
      },
    });

    await runWithSlots(slotCount, bundles, async (bundle, slotIndex) => {
      const item = await processBundleOnSlot({
        slot: slots[slotIndex],
        bundle,
        config,
        batchId,
        promptTemplate: agentFiles.prompt,
        batchDir,
        extractedDir,
        outDir,
        projectShaders,
        projectComputes,
        verifySemaphore,
        server,
        hostEnv,
        secrets: allSecrets,
        providerAbort,
        logger,
        signal,
      });
      items.push(item);
    });
    batchAborted = providerAbort.signal.aborted;
  }

  const passed = items.filter((i) => i.status === "passed").length;
  const failed = items.filter((i) => i.status === "failed").length;
  const skipped = items.filter((i) => i.status === "skipped").length;

  const summary: ShaderReconstructBatchSummary = {
    batchId,
    batchDirectory: batchDir,
    model: config.model,
    status: failed === 0 && !batchAborted ? "passed" : "failed",
    durationMs: Math.round(performance.now() - startedAt),
    counts: { total: items.length, passed, failed, skipped },
    items,
  };

  await writeTextAtomic(join(batchDir, "summary.json"), `${JSON.stringify(summary, null, 2)}\n`);
  return summary;
}
