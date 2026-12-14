import { ensureDir } from "@std/fs/ensure-dir";
import { walk } from "@std/fs/walk";
import type { Logger } from "@std/log";
import { dirname, join, relative, resolve } from "@std/path";
import { applyCaseCollisionRemaps, planCaseCollisionRemaps } from "./case_collisions.ts";
import type { LocalAssemblySpec, UnityBootstrapConfig } from "./config.ts";
import {
  buildAsmdefMeta,
  buildCsMeta,
  compileExcludeMatchers,
  deterministicGuid,
  ensureFolderMetaTree,
  ensureUrpProjectSettings,
  exists,
  isExcluded,
  patchManifestJson,
  removePluginAndMeta,
} from "./fs_ops.ts";
import {
  patchProjectSettingsForRgbmLightmaps,
  scanAndFixAssetTree,
  SPRITE_PACKAGE_NAME,
  SPRITE_PACKAGE_VERSION,
} from "./project_fixes.ts";
import { type RebindReport, runSfmRebind, syncDirectory } from "./unity_runner.ts";

export interface PrepareResult {
  primaryScriptsCopied: number;
  primaryScriptsSkipped: number;
  localAssembliesInstalled: string[];
  externalPluginsReplaced: string[];
  packagesMerged: number;
  pluginsRemoved: string[];
  urpProjectSettingsCreated: boolean;
  rgbmLightmapSettingsPatched: boolean;
  oggMetasQualityFixed: number;
  caseCollisionsResolved: number;
  spritePackageAdded: boolean;
  localRebinds: RebindReport[];
}

async function installLocalAssembly(
  config: UnityBootstrapConfig,
  spec: LocalAssemblySpec,
  excludeMatchers: readonly RegExp[],
  logger: Logger,
  signal?: AbortSignal,
): Promise<RebindReport | null> {
  const srcDir = spec.sourceDir ? resolve(config.repoRoot, spec.sourceDir) : join(config.loweredRoot, spec.name);
  if (!(await exists(srcDir))) {
    throw new Error(`Local assembly source directory not found for '${spec.name}': ${srcDir}`);
  }
  const destRoot = resolve(config.targetDir, spec.destDir);
  logger.info(`Installing local assembly '${spec.name}' -> ${spec.destDir}`);

  if (!config.dryRun) {
    await ensureDir(destRoot);
    await ensureFolderMetaTree(config.targetDir, destRoot, false);
  }

  const localCasePlan = await planCaseCollisionRemaps(srcDir, excludeMatchers);
  const localRemapMap = new Map(localCasePlan.remaps.map((r) => [r.srcRel, r.destRel]));

  let copied = 0;
  for await (const entry of walk(srcDir, { includeDirs: false })) {
    const rel = relative(srcDir, entry.path).replaceAll("\\", "/");
    if (isExcluded(rel, excludeMatchers)) continue;
    const destRel = localRemapMap.get(rel) ?? rel;
    const destFile = join(destRoot, destRel);
    if (!config.dryRun) {
      await ensureDir(dirname(destFile));
      await ensureFolderMetaTree(config.targetDir, dirname(destFile), false);
      await Deno.copyFile(entry.path, destFile);
      if (rel.endsWith(".cs")) {
        const metaPath = `${destFile}.meta`;
        if (!(await exists(metaPath))) {
          const relFromProject = relative(config.targetDir, destFile).replaceAll("\\", "/");
          const guid = await deterministicGuid(`sfm-cs:${relFromProject}`);
          await Deno.writeTextFile(metaPath, buildCsMeta(guid));
        }
      }
    }
    copied++;
  }

  const asmdefPath = join(destRoot, `${spec.name}.asmdef`);
  const sourceProvidesAsmdef = await exists(join(srcDir, `${spec.name}.asmdef`));
  if (!sourceProvidesAsmdef) {
    const asmdefContent = JSON.stringify(
      {
        name: spec.name,
        rootNamespace: "",
        references: spec.references,
        includePlatforms: [],
        excludePlatforms: [],
        allowUnsafeCode: spec.allowUnsafeCode,
        overrideReferences: false,
        precompiledReferences: [],
        autoReferenced: spec.autoReferenced,
        defineConstraints: [],
        versionDefines: [],
        noEngineReferences: false,
      },
      null,
      4,
    ) + "\n";
    if (!config.dryRun) {
      await Deno.writeTextFile(asmdefPath, asmdefContent);
    }
  }

  if (!config.dryRun) {
    const asmdefMetaPath = `${asmdefPath}.meta`;
    if (!(await exists(asmdefMetaPath))) {
      const relFromProject = relative(config.targetDir, asmdefPath).replaceAll("\\", "/");
      const guid = await deterministicGuid(`sfm-asmdef:${relFromProject}`);
      await Deno.writeTextFile(asmdefMetaPath, buildAsmdefMeta(guid));
    }
  }
  logger.info(
    `  Copied ${copied} file(s) and ${sourceProvidesAsmdef ? "preserved" : "wrote"} ${spec.name}.asmdef`,
  );

  if (!spec.stubDll) return null;
  const stubMeta = resolve(config.targetDir, `${spec.stubDll}.meta`);
  if (!(await exists(stubMeta))) {
    logger.info(`  Stub ${spec.stubDll}.meta already absent; skipping local rebind.`);
    return null;
  }

  const rebindArgs = ["--dll-meta", stubMeta, "--source-dir", destRoot];
  if (!spec.allowUnresolved) rebindArgs.push("--fail-on-unresolved");
  const report = await runSfmRebind(
    config,
    `local:${spec.name}`,
    rebindArgs,
    signal,
  );
  if (report.exitCode !== 0) {
    throw new Error(
      `Local assembly rebind failed for '${spec.name}' (exit ${report.exitCode}): ${JSON.stringify(report.summary)}`,
    );
  }
  await removePluginAndMeta(config.targetDir, spec.stubDll, config.dryRun);
  logger.info(`  Rebound and removed stub ${spec.stubDll}: ${JSON.stringify(report.summary)}`);
  return report;
}

export async function runPreparePhase(
  config: UnityBootstrapConfig,
  logger: Logger,
  signal?: AbortSignal,
): Promise<PrepareResult> {
  logger.info("=== Phase 1: prepare ===");
  if (!(await exists(config.exportedProjectDir))) {
    throw new Error(`ExportedProject directory not found: ${config.exportedProjectDir}`);
  }
  const primarySrc = config.primaryAssembly !== null ? join(config.loweredRoot, config.primaryAssembly) : null;
  if (primarySrc !== null && !(await exists(primarySrc))) {
    throw new Error(`Lowered primary assembly directory not found: ${primarySrc}`);
  }
  for (const ext of config.externalPlugins) {
    if (!(await exists(ext.source))) {
      throw new Error(
        `External plugin source missing: ${ext.source}. Run ./vendor/unity-plugins/fetch.sh first.`,
      );
    }
  }

  const excludeMatchers = compileExcludeMatchers(config.excludeFiles);
  const excludeAssetsMatchers = compileExcludeMatchers(config.excludeAssets);
  const assetsSrcDir = join(config.exportedProjectDir, "Assets");
  const assetsCasePlan = await planCaseCollisionRemaps(assetsSrcDir, excludeAssetsMatchers);

  for (const sub of ["Assets", "Packages", "ProjectSettings"]) {
    await syncDirectory(
      join(config.exportedProjectDir, sub),
      join(config.targetDir, sub),
      config.dryRun,
      logger,
      signal,
      sub === "Assets" ? [...config.excludeAssets, ...assetsCasePlan.rsyncExcludes] : [],
    );
  }

  const caseCollisionsResolved = await applyCaseCollisionRemaps(
    assetsSrcDir,
    join(config.targetDir, "Assets"),
    assetsCasePlan.remaps,
    config.dryRun,
  );
  if (caseCollisionsResolved > 0) {
    logger.info(
      `Disambiguated ${caseCollisionsResolved} case-colliding Asset(s) with preserved .meta GUIDs`,
    );
    for (const remap of assetsCasePlan.remaps) {
      if (remap.inResources) {
        logger.warn(
          `Case collision inside Resources/: ${remap.srcRel} -> ${remap.destRel} (verify Resources.Load path)`,
        );
      }
    }
  }

  await syncDirectory(config.templateDir, config.targetDir, config.dryRun, logger, signal);
  const unitySh = join(config.targetDir, "Tools", "unity.sh");
  if (!config.dryRun && (await exists(unitySh))) {
    await Deno.chmod(unitySh, 0o755).catch(() => {});
  }

  let urpProjectSettingsCreated = false;
  if (config.urpMaterialVersion !== null) {
    urpProjectSettingsCreated = await ensureUrpProjectSettings(
      config.targetDir,
      config.urpMaterialVersion,
      config.dryRun,
    );
    logger.info(
      urpProjectSettingsCreated
        ? `Wrote ProjectSettings/URPProjectSettings.asset (m_LastMaterialVersion: ${config.urpMaterialVersion})`
        : "ProjectSettings/URPProjectSettings.asset already present; preserving existing file.",
    );
  }

  const assetScan = await scanAndFixAssetTree(
    config.targetDir,
    config.dryRun,
    config.exportedProjectDir,
  );
  const rgbmResult = await patchProjectSettingsForRgbmLightmaps(
    config.targetDir,
    config.dryRun,
    assetScan.rgbmDetected,
    config.exportedProjectDir,
  );
  if (rgbmResult.patched) {
    logger.info(
      "Detected RGBM lightmaps; patched ProjectSettings/ProjectSettings.asset (Standalone lightmap encoding = Normal).",
    );
  } else if (rgbmResult.rgbmDetected) {
    logger.info(
      "Detected RGBM lightmaps; ProjectSettings/ProjectSettings.asset already configures lightmap encoding.",
    );
  }

  const oggMetasQualityFixed = assetScan.oggMetasQualityFixed;
  logger.info(`Updated quality: 0 -> 0.75 in ${oggMetasQualityFixed} .ogg.meta file(s)`);

  let primaryScriptsCopied = 0;
  let primaryScriptsSkipped = 0;
  if (primarySrc !== null && config.primaryAssembly !== null) {
    const primaryDest = resolve(config.targetDir, config.primaryAssemblyDest);
    const primaryCasePlan = await planCaseCollisionRemaps(primarySrc, excludeMatchers);
    const primaryRemapMap = new Map(primaryCasePlan.remaps.map((r) => [r.srcRel, r.destRel]));
    for await (const entry of walk(primarySrc, { includeDirs: false })) {
      const rel = relative(primarySrc, entry.path).replaceAll("\\", "/");
      if (isExcluded(rel, excludeMatchers)) {
        primaryScriptsSkipped++;
        continue;
      }
      const destRel = primaryRemapMap.get(rel) ?? rel;
      const destFile = join(primaryDest, destRel);
      if (!config.dryRun) {
        await ensureDir(dirname(destFile));
        await Deno.copyFile(entry.path, destFile);
      }
      primaryScriptsCopied++;
    }
    logger.info(
      `Overlayed ${config.primaryAssembly}: copied=${primaryScriptsCopied}, skipped=${primaryScriptsSkipped}`,
    );
  } else {
    logger.info("No primaryAssembly configured; skipping primary assembly overlay.");
  }

  const localAssembliesInstalled: string[] = [];
  const localRebinds: RebindReport[] = [];
  for (const asm of config.localAssemblies) {
    const report = await installLocalAssembly(config, asm, excludeMatchers, logger, signal);
    localAssembliesInstalled.push(asm.name);
    if (report) localRebinds.push(report);
  }

  const externalPluginsReplaced: string[] = [];
  for (const ext of config.externalPlugins) {
    const destPath = resolve(config.targetDir, ext.dest);
    const metaPath = `${destPath}.meta`;
    const fallbackMeta = resolve(config.exportedProjectDir, `${ext.dest}.meta`);
    if (ext.preserveMeta && !(await exists(metaPath)) && !(config.dryRun && (await exists(fallbackMeta)))) {
      throw new Error(`Expected existing meta file to preserve GUID: ${metaPath}`);
    }
    if (!config.dryRun) {
      await ensureDir(dirname(destPath));
      await Deno.copyFile(ext.source, destPath);
    }
    externalPluginsReplaced.push(ext.dest);
    logger.info(`Replaced external plugin ${ext.dest} from ${ext.source}`);
  }

  const ensureIfMissing = assetScan.spritesDetected ? { [SPRITE_PACKAGE_NAME]: SPRITE_PACKAGE_VERSION } : undefined;
  const { configured, updated, addedMissing } = await patchManifestJson(
    config.targetDir,
    config.exportedProjectDir,
    config.packages,
    config.dryRun,
    ensureIfMissing,
  );
  const spritePackageAdded = addedMissing.includes(SPRITE_PACKAGE_NAME);
  logger.info(`Patched Packages/manifest.json (${configured} configured, ${updated} updated)`);
  if (spritePackageAdded) {
    logger.info(
      `Detected Sprite assets; added ${SPRITE_PACKAGE_NAME}@${SPRITE_PACKAGE_VERSION} to Packages/manifest.json`,
    );
  }

  const pluginsRemoved: string[] = [];
  for (const relDll of config.removePlugins) {
    if (await removePluginAndMeta(config.targetDir, relDll, config.dryRun)) {
      pluginsRemoved.push(relDll);
    }
  }
  logger.info(`Removed ${pluginsRemoved.length} zero-ref stub plugin(s)`);

  return {
    primaryScriptsCopied,
    primaryScriptsSkipped,
    localAssembliesInstalled,
    externalPluginsReplaced,
    packagesMerged: configured,
    pluginsRemoved,
    urpProjectSettingsCreated,
    rgbmLightmapSettingsPatched: rgbmResult.patched,
    oggMetasQualityFixed,
    caseCollisionsResolved,
    spritePackageAdded,
    localRebinds,
  };
}
