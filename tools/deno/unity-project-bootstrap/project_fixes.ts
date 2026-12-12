import { ensureDir } from "@std/fs/ensure-dir";
import { walk } from "@std/fs/walk";
import { join, relative } from "@std/path";
import { exists } from "./fs_ops.ts";

const LIGHTMAP_CANDIDATE_SUFFIXES = [".texture2d", ".asset", ".exr.meta", ".png.meta"] as const;
const TEXTURE_META_SUFFIXES = [
  ".png.meta",
  ".jpg.meta",
  ".jpeg.meta",
  ".tga.meta",
  ".psd.meta",
  ".tif.meta",
  ".tiff.meta",
  ".bmp.meta",
  ".gif.meta",
  ".webp.meta",
  ".exr.meta",
  ".hdr.meta",
  ".dds.meta",
  ".ktx.meta",
  ".pvr.meta",
] as const;
const LIGHTMAP_HEADER_READ_BYTES = 65_536;
const RGBM_LIGHTMAP_PATTERN = /^[ \t]*m_LightmapFormat:[ \t]*2[ \t]*\r?$/m;
const EMPTY_LIGHTMAP_ENCODING_PATTERN = /^([ \t]*)m_BuildTargetGroupLightmapEncodingQuality:[ \t]*\[\][ \t]*(\r?)$/m;

const AUDIO_IMPORTER_PATTERN = /^AudioImporter:[ \t]*\r?$/m;
const OGG_QUALITY_ZERO_PATTERN = /^([ \t]+quality:[ \t]*)0[ \t]*(\r?)$/gm;
const DEFAULT_OGG_QUALITY = "0.75";

const TEXTURE_IMPORTER_PATTERN = /^TextureImporter:[ \t]*\r?$/m;
const SPRITE_TEXTURE_TYPE_PATTERN = /^[ \t]+textureType:[ \t]*8[ \t]*\r?$/m;
export const SPRITE_PACKAGE_NAME = "com.unity.2d.sprite";
export const SPRITE_PACKAGE_VERSION = "1.0.0";

export interface RgbmLightmapPatchResult {
  rgbmDetected: boolean;
  patched: boolean;
}

function isLightmapCandidate(lowerFileName: string): boolean {
  return LIGHTMAP_CANDIDATE_SUFFIXES.some((suffix) => lowerFileName.endsWith(suffix));
}

function isTextureMetaCandidate(lowerFileName: string): boolean {
  return TEXTURE_META_SUFFIXES.some((suffix) => lowerFileName.endsWith(suffix));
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

    const checkLightmap = !rgbmDetected && isLightmapCandidate(lower);
    let checkSprite = !spritesDetected && isTextureMetaCandidate(lower);
    if (checkSprite) {
      const rel = relative(assetsDir, entry.path).replaceAll("\\", "/");
      if (rel === "Editor.meta" || rel.startsWith("Editor/")) checkSprite = false;
    }

    if (!checkLightmap && !checkSprite) continue;

    // Texture .meta files are small YAML; read once when both RGBM and Sprite checks apply.
    const text = checkSprite ? await Deno.readTextFile(entry.path) : await readHeadText(entry.path);
    if (checkLightmap && RGBM_LIGHTMAP_PATTERN.test(text)) rgbmDetected = true;
    if (checkSprite && TEXTURE_IMPORTER_PATTERN.test(text) && SPRITE_TEXTURE_TYPE_PATTERN.test(text)) {
      spritesDetected = true;
    }
  }

  return { rgbmDetected, spritesDetected, oggMetasQualityFixed };
}

export async function patchProjectSettingsForRgbmLightmaps(
  targetDir: string,
  dryRun: boolean,
  rgbmDetected: boolean,
  fallbackDir?: string,
): Promise<RgbmLightmapPatchResult> {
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
