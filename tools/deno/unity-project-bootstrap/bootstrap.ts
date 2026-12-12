import type { Logger } from "@std/log";
import { dirname, resolve } from "@std/path";
import type { BootstrapPhase, UnityBootstrapConfig } from "./config.ts";
import { exists } from "./fs_ops.ts";
import {
  type PrepareResult,
  type RebindPhaseResult,
  type ResolvePackagesResult,
  runPreparePhase,
  runRebindPhase,
  runResolvePackagesPhase,
  runVerifyCompilePhase,
} from "./phases.ts";
import { type CompileLogReport, detectUnityExe } from "./unity_runner.ts";

export interface BootstrapSummary {
  targetDir: string;
  phase: BootstrapPhase;
  dryRun: boolean;
  unityExe: string | null;
  prepare?: PrepareResult;
  resolvePackages?: ResolvePackagesResult;
  rebind?: RebindPhaseResult;
  verifyCompile?: CompileLogReport;
  durationMs: number;
}

function shouldRun(selected: BootstrapPhase, target: Exclude<BootstrapPhase, "all">): boolean {
  return selected === "all" || selected === target;
}

export async function runUnityBootstrap(
  config: UnityBootstrapConfig,
  logger: Logger,
  signal?: AbortSignal,
): Promise<BootstrapSummary> {
  const startedAt = Date.now();
  const needsUnityPhase = shouldRun(config.phase, "resolve-packages") ||
    shouldRun(config.phase, "rebind") ||
    shouldRun(config.phase, "verify-compile");

  let unityExe: string | null = null;
  if (needsUnityPhase) {
    try {
      unityExe = await detectUnityExe(config);
    } catch (error) {
      if (!config.dryRun) throw error;
      logger.warn(`Unity executable not found during dry-run; continuing without Unity.exe (${error})`);
    }
  }
  const unityDataDir = unityExe ? resolve(dirname(unityExe), "Data") : null;

  if (!(await exists(config.sfmToolsDll))) {
    throw new Error(`Sfm.Tools Release DLL not found at ${config.sfmToolsDll}`);
  }
  if (!(await exists(config.targetDir))) {
    throw new Error(`Target Unity project directory does not exist: ${config.targetDir}`);
  }

  const summary: BootstrapSummary = {
    targetDir: config.targetDir,
    phase: config.phase,
    dryRun: config.dryRun,
    unityExe,
    durationMs: 0,
  };

  if (shouldRun(config.phase, "prepare")) {
    summary.prepare = await runPreparePhase(config, logger, signal);
  }
  if (shouldRun(config.phase, "resolve-packages")) {
    summary.resolvePackages = await runResolvePackagesPhase(config, logger, signal, unityExe ?? undefined);
  }
  if (shouldRun(config.phase, "rebind")) {
    summary.rebind = await runRebindPhase(config, unityDataDir, logger, signal);
  }
  if (shouldRun(config.phase, "verify-compile")) {
    summary.verifyCompile = await runVerifyCompilePhase(config, logger, signal, unityExe ?? undefined);
  }

  summary.durationMs = Date.now() - startedAt;
  return summary;
}
