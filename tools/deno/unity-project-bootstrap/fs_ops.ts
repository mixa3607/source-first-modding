import { ensureDir } from "@std/fs/ensure-dir";
import { globToRegExp, join, relative, resolve } from "@std/path";

export async function exists(path: string): Promise<boolean> {
  try {
    await Deno.stat(path);
    return true;
  } catch (error) {
    if (error instanceof Deno.errors.NotFound) return false;
    throw error;
  }
}

export async function deterministicGuid(seed: string): Promise<string> {
  const bytes = new TextEncoder().encode(seed);
  const digest = await crypto.subtle.digest("SHA-256", bytes);
  return Array.from(new Uint8Array(digest).slice(0, 16), (b) => b.toString(16).padStart(2, "0")).join("");
}

export function buildFolderMeta(guid: string): string {
  return `fileFormatVersion: 2
guid: ${guid}
folderAsset: yes
DefaultImporter:
  externalObjects: {}
  userData: 
  assetBundleName: 
  assetBundleVariant: 
`;
}

export function buildCsMeta(guid: string): string {
  return `fileFormatVersion: 2
guid: ${guid}
MonoImporter:
  externalObjects: {}
  serializedVersion: 2
  defaultReferences: []
  executionOrder: 0
  icon: {instanceID: 0}
  userData: 
  assetBundleName: 
  assetBundleVariant: 
`;
}

export function buildAsmdefMeta(guid: string): string {
  return `fileFormatVersion: 2
guid: ${guid}
AssemblyDefinitionImporter:
  externalObjects: {}
  userData: 
  assetBundleName: 
  assetBundleVariant: 
`;
}

export async function ensureFolderMetaTree(rootDir: string, leafDir: string, dryRun: boolean): Promise<void> {
  const rel = relative(rootDir, leafDir).replaceAll("\\", "/");
  if (!rel || rel.startsWith("..")) return;
  const parts = rel.split("/");
  let cur = rootDir;
  for (const part of parts) {
    cur = join(cur, part);
    const relCur = relative(rootDir, cur).replaceAll("\\", "/");
    if (!relCur.startsWith("Assets/")) continue;
    const metaPath = `${cur}.meta`;
    if (!(await exists(metaPath)) && !dryRun) {
      const guid = await deterministicGuid(`sfm-folder:${relCur}`);
      await Deno.writeTextFile(metaPath, buildFolderMeta(guid));
    }
  }
}

export function compileExcludeMatchers(patterns: readonly string[]): RegExp[] {
  return patterns.map((pattern) => globToRegExp(pattern, { extended: true, globstar: true }));
}

export function isExcluded(relPosix: string, matchers: readonly RegExp[]): boolean {
  const baseName = relPosix.split("/").pop() ?? relPosix;
  return matchers.some((rx) => rx.test(relPosix) || rx.test(baseName));
}

export async function removePluginAndMeta(targetDir: string, relDll: string, dryRun: boolean): Promise<boolean> {
  const fullDll = resolve(targetDir, relDll);
  const fullMeta = `${fullDll}.meta`;
  let removed = false;
  for (const path of [fullDll, fullMeta]) {
    if (await exists(path)) {
      if (!dryRun) await Deno.remove(path);
      removed = true;
    }
  }
  return removed;
}

export async function patchManifestJson(
  targetDir: string,
  fallbackManifestDir: string,
  packages: Record<string, string>,
  dryRun: boolean,
  ensureIfMissing?: Readonly<Record<string, string>>,
): Promise<{ configured: number; updated: number; addedMissing: string[] }> {
  const manifestPath = join(targetDir, "Packages", "manifest.json");
  const readPath = (await exists(manifestPath)) ? manifestPath : join(fallbackManifestDir, "Packages", "manifest.json");
  const raw = JSON.parse(await Deno.readTextFile(readPath)) as {
    dependencies?: Record<string, string>;
    [key: string]: unknown;
  };
  const deps: Record<string, string> = { ...(raw.dependencies ?? {}) };
  let updated = 0;
  for (const [pkg, version] of Object.entries(packages)) {
    if (deps[pkg] !== version) {
      deps[pkg] = version;
      updated++;
    }
  }
  const addedMissing: string[] = [];
  if (ensureIfMissing) {
    for (const [pkg, version] of Object.entries(ensureIfMissing)) {
      if (!Object.hasOwn(deps, pkg)) {
        deps[pkg] = version;
        addedMissing.push(pkg);
        updated++;
      }
    }
  }
  raw.dependencies = Object.fromEntries(Object.entries(deps).sort(([a], [b]) => a.localeCompare(b)));
  if (!dryRun) {
    await ensureDir(join(targetDir, "Packages"));
    await Deno.writeTextFile(manifestPath, JSON.stringify(raw, null, 2) + "\n");
  }
  return { configured: Object.keys(packages).length, updated, addedMissing };
}

export function buildUrpProjectSettingsAsset(materialVersion: number): string {
  return `%YAML 1.1
%TAG !u! tag:unity3d.com,2011:
--- !u!114 &1
MonoBehaviour:
  m_ObjectHideFlags: 61
  m_CorrespondingSourceObject: {fileID: 0}
  m_PrefabInstance: {fileID: 0}
  m_PrefabAsset: {fileID: 0}
  m_GameObject: {fileID: 0}
  m_Enabled: 1
  m_EditorHideFlags: 0
  m_Script: {fileID: 11500000, guid: 247994e1f5a72c2419c26a37e9334c01, type: 3}
  m_Name: 
  m_EditorClassIdentifier: 
  m_LastMaterialVersion: ${materialVersion}
`;
}

export async function ensureUrpProjectSettings(
  targetDir: string,
  materialVersion: number,
  dryRun: boolean,
): Promise<boolean> {
  const settingsPath = join(targetDir, "ProjectSettings", "URPProjectSettings.asset");
  if (await exists(settingsPath)) return false;
  if (!dryRun) {
    await ensureDir(join(targetDir, "ProjectSettings"));
    await Deno.writeTextFile(settingsPath, buildUrpProjectSettingsAsset(materialVersion));
  }
  return true;
}
