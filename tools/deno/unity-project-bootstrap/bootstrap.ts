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
  unityExe: string;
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
  const unityExe = await detectUnityExe(config);
  const unityDataDir = resolve(dirname(unityExe), "Data");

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
    summary.resolvePackages = await runResolvePackagesPhase(config, logger, signal, unityExe);
  }
  if (shouldRun(config.phase, "rebind")) {
    summary.rebind = await runRebindPhase(config, unityDataDir, logger, signal);
  }
  if (shouldRun(config.phase, "verify-compile")) {
    summary.verifyCompile = await runVerifyCompilePhase(config, logger, signal, unityExe);
  }

  summary.durationMs = Date.now() - startedAt;
  return summary;
}
