import type { Logger } from "@std/log";
import { join } from "@std/path";
import type { UnityBootstrapConfig } from "./config.ts";
import { exists } from "./fs_ops.ts";
import { assertNoUpmResolutionErrors, type CompileLogReport, runSfmParseLog, runUnityCompile } from "./unity_runner.ts";

export { type PrepareResult, runPreparePhase } from "./prepare_phase.ts";
export { type RebindPhaseResult, runRebindPhase } from "./rebind_phase.ts";

export interface ResolvePackagesResult {
  unityExitCode: number;
  packageCacheEntries: number;
}

export async function runResolvePackagesPhase(
  config: UnityBootstrapConfig,
  logger: Logger,
  signal?: AbortSignal,
  unityExe?: string,
): Promise<ResolvePackagesResult> {
  logger.info("=== Phase 2: resolve-packages (Unity batchmode compile #1) ===");
  const unityExitCode = await runUnityCompile(config.targetDir, config.dryRun, signal, unityExe);
  logger.info(`Unity compile #1 exited with code ${unityExitCode} (stub DLLs may remain until Phase 3).`);

  await assertNoUpmResolutionErrors(config.targetDir, config.dryRun);

  const cacheDir = join(config.targetDir, "Library", "PackageCache");
  let packageCacheEntries = 0;
  if (await exists(cacheDir)) {
    for await (const _ of Deno.readDir(cacheDir)) packageCacheEntries++;
  }
  if (!config.dryRun && packageCacheEntries === 0) {
    throw new Error(
      `Unity compile #1 did not populate ${cacheDir}. Inspect ${join(config.targetDir, "Logs", "batch-compile.log")}.`,
    );
  }
  logger.info(`Library/PackageCache populated with ${packageCacheEntries} package(s).`);
  return { unityExitCode, packageCacheEntries };
}

export async function runVerifyCompilePhase(
  config: UnityBootstrapConfig,
  logger: Logger,
  signal?: AbortSignal,
  unityExe?: string,
): Promise<CompileLogReport> {
  logger.info("=== Phase 4: verify-compile (Unity batchmode compile #2) ===");
  const unityExitCode = await runUnityCompile(config.targetDir, config.dryRun, signal, unityExe);
  const report = await runSfmParseLog(config, unityExitCode, signal);
  logger.info(
    `Final compile: unityExitCode=${report.unityExitCode}, errors=${report.errors}, warnings=${report.warnings}`,
  );
  return report;
}
