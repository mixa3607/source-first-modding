import type { Logger } from "@std/log";
import { resolve } from "@std/path";
import type { UnityBootstrapConfig } from "./config.ts";
import { exists, removePluginAndMeta } from "./fs_ops.ts";
import { unpackConfiguredPackageResources, type UnpackUnityPackageResult } from "./package_resources.ts";
import { type RebindReport, runSfmFixSerializeRefs, runSfmRebind } from "./unity_runner.ts";

export interface RebindPhaseResult {
  unpackedResources: UnpackUnityPackageResult[];
  report: RebindReport;
  relaxedReport?: RebindReport;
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

  const commonArgs: string[] = [];
  if (unityDataDir && (await exists(unityDataDir))) {
    commonArgs.push("--unity-data", unityDataDir);
  }

  const strictMetas: string[] = [];
  const relaxedMetas: string[] = [];
  const activeDlls: string[] = [];
  for (const plugin of config.rebindPlugins) {
    const metaPath = resolve(config.targetDir, `${plugin.dll}.meta`);
    if (await exists(metaPath)) {
      activeDlls.push(plugin.dll);
      if (plugin.allowUnresolved) relaxedMetas.push(metaPath);
      else strictMetas.push(metaPath);
    } else {
      logger.info(`  Skipping absent plugin meta: ${plugin.dll}.meta`);
    }
  }

  const assetRemapArgs: string[] = [];
  if (config.remapShaders) {
    for (const dir of config.dummyShaderDirs) {
      const fullDir = resolve(config.targetDir, dir);
      if (await exists(fullDir)) assetRemapArgs.push("--dummy-shader-dir", fullDir);
    }
  }
  if (config.dedupDummyShaders) {
    assetRemapArgs.push("--dedup-dummy-shaders");
  }
  if (config.remapComputes) {
    for (const dir of config.dummyComputeDirs) {
      const fullDir = resolve(config.targetDir, dir);
      if (await exists(fullDir)) assetRemapArgs.push("--dummy-compute-dir", fullDir);
    }
  }

  const runRelaxedOnly = strictMetas.length === 0 && relaxedMetas.length > 0;
  const hasPrimaryTargets = strictMetas.length > 0 || runRelaxedOnly || assetRemapArgs.length > 0;
  let report: RebindReport;
  if (!hasPrimaryTargets) {
    logger.info("No UPM plugin metas or asset remaps to apply; skipping primary rebind.");
    report = { label: "upm-plugins", exitCode: 0, summary: { skipped: true } };
  } else {
    const primaryArgs = [
      ...commonArgs,
      ...(runRelaxedOnly ? relaxedMetas : strictMetas).flatMap((m) => ["--dll-meta", m]),
      ...assetRemapArgs,
      ...(runRelaxedOnly ? [] : ["--fail-on-unresolved"]),
    ];

    report = await runSfmRebind(config, "upm-plugins", primaryArgs, signal);
    logger.info(`UPM rebind finished (exit ${report.exitCode}): ${JSON.stringify(report.summary)}`);
    if (report.exitCode !== 0) {
      throw new Error(`UPM plugin rebind failed (exit ${report.exitCode}): ${JSON.stringify(report.summary)}`);
    }
  }

  let relaxedReport: RebindReport | undefined;
  if (!runRelaxedOnly && relaxedMetas.length > 0) {
    const relaxedArgs = [
      ...commonArgs,
      ...relaxedMetas.flatMap((m) => ["--dll-meta", m]),
    ];
    relaxedReport = await runSfmRebind(config, "upm-plugins-relaxed", relaxedArgs, signal);
    logger.info(
      `Relaxed UPM rebind finished (exit ${relaxedReport.exitCode}): ${JSON.stringify(relaxedReport.summary)}`,
    );
    if (relaxedReport.exitCode !== 0) {
      throw new Error(
        `Relaxed UPM plugin rebind failed (exit ${relaxedReport.exitCode}): ${JSON.stringify(relaxedReport.summary)}`,
      );
    }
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

  return { unpackedResources, report, ...(relaxedReport ? { relaxedReport } : {}), pluginsRemoved, serializeRefFix };
}
