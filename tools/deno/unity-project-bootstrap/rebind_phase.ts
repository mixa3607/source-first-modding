import type { Logger } from "@std/log";
import { resolve } from "@std/path";
import type { UnityBootstrapConfig } from "./config.ts";
import { exists, removePluginAndMeta } from "./fs_ops.ts";
import { unpackConfiguredPackageResources, type UnpackUnityPackageResult } from "./package_resources.ts";
import { type RebindReport, runSfmFixSerializeRefs, runSfmRebind } from "./unity_runner.ts";

export interface RebindPhaseResult {
  unpackedResources: UnpackUnityPackageResult[];
  report: RebindReport;
  pluginsRemoved: string[];
  serializeRefFix?: RebindReport;
}

export async function runRebindPhase(
  config: UnityBootstrapConfig,
  unityDataDir: string | null,
  logger: Logger,
  signal?: AbortSignal,
): Promise<RebindPhaseResult> {
  logger.info("=== Phase 3: rebind (package resources + UPM plugins + shaders) ===");
  const unpackedResources = await unpackConfiguredPackageResources(config, logger);

  const rebindArgs: string[] = [];
  if (unityDataDir && (await exists(unityDataDir))) {
    rebindArgs.push("--unity-data", unityDataDir);
  }

  const activeDlls: string[] = [];
  let requireZeroUnresolved = true;
  for (const plugin of config.rebindPlugins) {
    const metaPath = resolve(config.targetDir, `${plugin.dll}.meta`);
    if (await exists(metaPath)) {
      rebindArgs.push("--dll-meta", metaPath);
      activeDlls.push(plugin.dll);
      if (plugin.allowUnresolved) requireZeroUnresolved = false;
    } else {
      logger.info(`  Skipping absent plugin meta: ${plugin.dll}.meta`);
    }
  }

  if (config.remapShaders) {
    for (const dir of config.dummyShaderDirs) {
      const fullDir = resolve(config.targetDir, dir);
      if (await exists(fullDir)) rebindArgs.push("--dummy-shader-dir", fullDir);
    }
  }
  if (config.dedupDummyShaders) {
    rebindArgs.push("--dedup-dummy-shaders");
  }
  if (config.remapComputes) {
    for (const dir of config.dummyComputeDirs) {
      const fullDir = resolve(config.targetDir, dir);
      if (await exists(fullDir)) rebindArgs.push("--dummy-compute-dir", fullDir);
    }
  }
  if (requireZeroUnresolved) {
    rebindArgs.push("--fail-on-unresolved");
  }

  const report = await runSfmRebind(config, "upm-plugins", rebindArgs, signal);
  logger.info(`UPM rebind finished (exit ${report.exitCode}): ${JSON.stringify(report.summary)}`);
  if (report.exitCode !== 0) {
    throw new Error(`UPM plugin rebind failed (exit ${report.exitCode}): ${JSON.stringify(report.summary)}`);
  }

  const pluginsRemoved: string[] = [];
  for (const relDll of activeDlls) {
    if (await removePluginAndMeta(config.targetDir, relDll, config.dryRun)) {
      pluginsRemoved.push(relDll);
    }
  }
  logger.info(`Removed ${pluginsRemoved.length} rebound UPM stub plugin(s)`);

  let serializeRefFix: RebindReport | undefined;
  if (config.fixSerializeRefV1) {
    serializeRefFix = await runSfmFixSerializeRefs(config, signal);
    logger.info(
      `SerializeReference v1 fix finished (exit ${serializeRefFix.exitCode}): ${
        JSON.stringify(serializeRefFix.summary)
      }`,
    );
    if (serializeRefFix.exitCode !== 0) {
      throw new Error(
        `SerializeReference v1 fix failed (exit ${serializeRefFix.exitCode}): ${
          JSON.stringify(serializeRefFix.summary)
        }`,
      );
    }
  }

  return { unpackedResources, report, pluginsRemoved, serializeRefFix };
}
