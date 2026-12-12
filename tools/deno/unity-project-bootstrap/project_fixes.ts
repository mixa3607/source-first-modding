import { ensureDir } from "@std/fs/ensure-dir";
import { walk } from "@std/fs/walk";
import { join, relative } from "@std/path";
import { exists } from "./fs_ops.ts";

const LIGHTMAP_CANDIDATE_SUFFIXES = [".texture2d", ".asset", ".exr.meta", ".png.meta"] as const;
const LIGHTMAP_HEADER_READ_BYTES = 65_536;
const RGBM_LIGHTMAP_PATTERN = /^[ \t]*m_LightmapFormat:[ \t]*2[ \t]*\r?$/m;
const EMPTY_LIGHTMAP_ENCODING_PATTERN = /^([ \t]*)m_BuildTargetGroupLightmapEncodingQuality:[ \t]*\[\][ \t]*(\r?)$/m;

const AUDIO_IMPORTER_PATTERN = /^AudioImporter:[ \t]*\r?$/m;
const OGG_QUALITY_ZERO_PATTERN = /^([ \t]+quality:[ \t]*)0[ \t]*(\r?)$/gm;
const DEFAULT_OGG_QUALITY = "0.75";

const TEXTURE_IMPORTER_PATTERN = /^TextureImporter:[ \t]*\r?$/m;
const SPRITE_TEXTURE_TYPE_PATTERN = /^[ \t]+textureType:[ \t]*8[ \t]*\r?$/m;
const SPRITE_PACKAGE_NAME = "com.unity.2d.sprite";
const SPRITE_PACKAGE_VERSION = "1.0.0";

export interface RgbmLightmapPatchResult {
  rgbmDetected: boolean;
  patched: boolean;
}

export interface SpritePackageResult {
  spritesDetected: boolean;
  added: boolean;
}

function isLightmapCandidate(fileName: string): boolean {
  const lower = fileName.toLowerCase();
  return LIGHTMAP_CANDIDATE_SUFFIXES.some((suffix) => lower.endsWith(suffix));
}

async function readHeadText(path: string, maxBytes = LIGHTMAP_HEADER_READ_BYTES): Promise<string> {
  const file = await Deno.open(path, { read: true });
  try {
    const buffer = new Uint8Array(maxBytes);
    let offset = 0;
    while (offset < maxBytes) {
      const bytesRead = await file.read(buffer.subarray(offset));
      if (bytesRead === null) break;
      offset += bytesRead;
    }
    return new TextDecoder().decode(buffer.subarray(0, offset));
  } finally {
    file.close();
  }
}

async function resolveAssetsDir(targetDir: string, dryRun: boolean, fallbackDir?: string): Promise<string> {
  const targetAssetsDir = join(targetDir, "Assets");
  if (await exists(targetAssetsDir)) return targetAssetsDir;
  if (dryRun && fallbackDir) return join(fallbackDir, "Assets");
  return targetAssetsDir;
}

export interface AssetTreeScanResult {
  rgbmDetected: boolean;
  spritesDetected: boolean;
  oggMetasQualityFixed: number;
}

/**
 * Single-pass walk over `Assets/` to detect RGBM lightmaps, Sprite textures, and fix `.ogg.meta`
 * quality=0 entries without paying 3 sequential drvfs/NTFS traversals.
 */
export async function scanAndFixAssetTree(
  targetDir: string,
  dryRun: boolean,
  fallbackDir?: string,
): Promise<AssetTreeScanResult> {
  const assetsDir = await resolveAssetsDir(targetDir, dryRun, fallbackDir);
  if (!(await exists(assetsDir))) {
    return { rgbmDetected: false, spritesDetected: false, oggMetasQualityFixed: 0 };
  }

  let rgbmDetected = false;
  let spritesDetected = false;
  let oggMetasQualityFixed = 0;

  for await (const entry of walk(assetsDir, { includeDirs: false })) {
    const lower = entry.name.toLowerCase();

    if (!rgbmDetected && isLightmapCandidate(lower)) {
      const head = await readHeadText(entry.path);
      if (RGBM_LIGHTMAP_PATTERN.test(head)) rgbmDetected = true;
    }

    if (lower.endsWith(".ogg.meta")) {
      const content = await Deno.readTextFile(entry.path);
      if (AUDIO_IMPORTER_PATTERN.test(content)) {
        const updated = content.replace(
          OGG_QUALITY_ZERO_PATTERN,
          (_match, prefix: string, cr: string) => `${prefix}${DEFAULT_OGG_QUALITY}${cr}`,
        );
        if (updated !== content) {
          if (!dryRun) {
            await Deno.writeTextFile(entry.path, updated);
          }
          oggMetasQualityFixed++;
        }
      }
      continue;
    }

    if (!spritesDetected && lower.endsWith(".meta")) {
      const rel = relative(assetsDir, entry.path).replaceAll("\\", "/");
      if (rel === "Editor.meta" || rel.startsWith("Editor/")) continue;
      const content = await Deno.readTextFile(entry.path);
      if (TEXTURE_IMPORTER_PATTERN.test(content) && SPRITE_TEXTURE_TYPE_PATTERN.test(content)) {
        spritesDetected = true;
      }
    }
  }

  return { rgbmDetected, spritesDetected, oggMetasQualityFixed };
}

export async function detectRgbmLightmaps(assetsDir: string): Promise<boolean> {
  if (!(await exists(assetsDir))) return false;
  for await (const entry of walk(assetsDir, { includeDirs: false })) {
    if (!isLightmapCandidate(entry.name)) continue;
    const head = await readHeadText(entry.path);
    if (RGBM_LIGHTMAP_PATTERN.test(head)) return true;
  }
  return false;
}

export async function patchProjectSettingsForRgbmLightmaps(
  targetDir: string,
  dryRun: boolean,
  fallbackDir?: string,
  precomputedRgbmDetected?: boolean,
): Promise<RgbmLightmapPatchResult> {
  const rgbmDetected = precomputedRgbmDetected ??
    await detectRgbmLightmaps(await resolveAssetsDir(targetDir, dryRun, fallbackDir));
  if (!rgbmDetected) {
    return { rgbmDetected: false, patched: false };
  }

  const targetSettingsPath = join(targetDir, "ProjectSettings", "ProjectSettings.asset");
  const readPath = (await exists(targetSettingsPath))
    ? targetSettingsPath
    : (dryRun && fallbackDir ? join(fallbackDir, "ProjectSettings", "ProjectSettings.asset") : targetSettingsPath);
  if (!(await exists(readPath))) {
    return { rgbmDetected: true, patched: false };
  }

  const content = await Deno.readTextFile(readPath);
  if (!EMPTY_LIGHTMAP_ENCODING_PATTERN.test(content)) {
    return { rgbmDetected: true, patched: false };
  }

  const eol = content.includes("\r\n") ? "\r\n" : "\n";
  const updated = content.replace(
    EMPTY_LIGHTMAP_ENCODING_PATTERN,
    (_match, indent: string, cr: string) =>
      `${indent}m_BuildTargetGroupLightmapEncodingQuality:${eol}${indent}- m_BuildTarget: Standalone${eol}${indent}  m_EncodingQuality: 1${cr}`,
  );

  if (!dryRun) {
    await ensureDir(join(targetDir, "ProjectSettings"));
    await Deno.writeTextFile(targetSettingsPath, updated);
  }
  return { rgbmDetected: true, patched: true };
}

export async function fixOggMetaQuality(
  targetDir: string,
  dryRun: boolean,
  fallbackDir?: string,
): Promise<number> {
  const assetsDir = await resolveAssetsDir(targetDir, dryRun, fallbackDir);
  if (!(await exists(assetsDir))) return 0;

  let updatedCount = 0;
  for await (const entry of walk(assetsDir, { includeDirs: false })) {
    if (!entry.name.toLowerCase().endsWith(".ogg.meta")) continue;
    const content = await Deno.readTextFile(entry.path);
    if (!AUDIO_IMPORTER_PATTERN.test(content)) continue;

    const updated = content.replace(
      OGG_QUALITY_ZERO_PATTERN,
      (_match, prefix: string, cr: string) => `${prefix}${DEFAULT_OGG_QUALITY}${cr}`,
    );
    if (updated === content) continue;

    if (!dryRun) {
      await Deno.writeTextFile(entry.path, updated);
    }
    updatedCount++;
  }
  return updatedCount;
}

export async function detectSpriteAssets(assetsDir: string): Promise<boolean> {
  if (!(await exists(assetsDir))) return false;
  for await (const entry of walk(assetsDir, { includeDirs: false })) {
    if (!entry.name.toLowerCase().endsWith(".meta")) continue;
    const rel = relative(assetsDir, entry.path).replaceAll("\\", "/");
    if (rel === "Editor.meta" || rel.startsWith("Editor/")) continue;

    const content = await Deno.readTextFile(entry.path);
    if (!TEXTURE_IMPORTER_PATTERN.test(content)) continue;
    if (SPRITE_TEXTURE_TYPE_PATTERN.test(content)) return true;
  }
  return false;
}

export async function ensureSpritePackageInManifest(
  targetDir: string,
  dryRun: boolean,
  fallbackDir?: string,
  configuredPackages?: Readonly<Record<string, string>>,
  precomputedSpritesDetected?: boolean,
): Promise<SpritePackageResult> {
  const spritesDetected = precomputedSpritesDetected ??
    await detectSpriteAssets(await resolveAssetsDir(targetDir, dryRun, fallbackDir));
  if (!spritesDetected) {
    return { spritesDetected: false, added: false };
  }

  const manifestPath = join(targetDir, "Packages", "manifest.json");
  const readPath = (await exists(manifestPath))
    ? manifestPath
    : (fallbackDir ? join(fallbackDir, "Packages", "manifest.json") : manifestPath);
  if (!(await exists(readPath))) {
    return { spritesDetected: true, added: false };
  }

  const raw = JSON.parse(await Deno.readTextFile(readPath)) as {
    dependencies?: Record<string, string>;
    [key: string]: unknown;
  };
  const deps: Record<string, string> = { ...(raw.dependencies ?? {}) };
  if (
    Object.hasOwn(deps, SPRITE_PACKAGE_NAME) ||
    (dryRun && configuredPackages && Object.hasOwn(configuredPackages, SPRITE_PACKAGE_NAME))
  ) {
    return { spritesDetected: true, added: false };
  }

  deps[SPRITE_PACKAGE_NAME] = SPRITE_PACKAGE_VERSION;
  raw.dependencies = Object.fromEntries(Object.entries(deps).sort(([a], [b]) => a.localeCompare(b)));

  if (!dryRun) {
    await ensureDir(join(targetDir, "Packages"));
    await Deno.writeTextFile(manifestPath, JSON.stringify(raw, null, 2) + "\n");
  }
  return { spritesDetected: true, added: true };
}
