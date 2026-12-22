import { dirname, join, relative } from "@std/path";
import { removeIfExists, writeTextAtomic } from "../lib/paths.ts";

export interface ProjectShaderInfo {
  shaderName: string;
  assetPath: string;
  fullPath: string;
  guid: string | null;
  isDummy: boolean;
}

export interface ReconstructedShaderSidecar {
  shaderName: string;
  slug: string;
  guid: string | null;
  assetPath: string | null;
  sourceSha256: string;
  model: string;
  run: string;
  verifiedAt: string;
}

const SHADER_NAME_RE = /^\s*Shader\s+"([^"]+)"/m;
const META_GUID_RE = /^guid:\s*([0-9a-fA-F]{32})\s*$/m;

export function isDummyShaderSource(text: string): boolean {
  return text.includes("DummyShader") || text.includes("Hidden/InternalErrorShader");
}

async function tryReadMetaGuid(shaderPath: string): Promise<string | null> {
  try {
    const meta = await Deno.readTextFile(`${shaderPath}.meta`);
    const match = meta.match(META_GUID_RE);
    return match ? match[1].toLowerCase() : null;
  } catch {
    return null;
  }
}

export async function scanProjectShaders(unityProjectDir: string): Promise<ProjectShaderInfo[]> {
  const assetsDir = join(unityProjectDir, "Assets");
  const results: ProjectShaderInfo[] = [];

  async function walk(dir: string): Promise<void> {
    try {
      for await (const entry of Deno.readDir(dir)) {
        const full = join(dir, entry.name);
        if (entry.isDirectory) {
          await walk(full);
        } else if (entry.isFile && entry.name.endsWith(".shader")) {
          const text = await Deno.readTextFile(full);
          const match = text.slice(0, 4000).match(SHADER_NAME_RE);
          if (!match) continue;
          const assetPath = relative(unityProjectDir, full).replaceAll("\\", "/");
          results.push({
            shaderName: match[1],
            assetPath,
            fullPath: full,
            guid: await tryReadMetaGuid(full),
            isDummy: isDummyShaderSource(text),
          });
        }
      }
    } catch {
      // Ignore unreadable directories
    }
  }

  await walk(assetsDir);
  results.sort((a, b) => a.assetPath.localeCompare(b.assetPath));
  return results;
}

export function findProjectShaderTarget(
  indexed: readonly ProjectShaderInfo[],
  criteria: { guid?: string | null; assetPath?: string | null; shaderName: string },
): ProjectShaderInfo | null {
  if (criteria.guid) {
    const lower = criteria.guid.toLowerCase();
    const byGuid = indexed.find((item) => item.guid?.toLowerCase() === lower);
    if (byGuid) return byGuid;
  }
  if (criteria.assetPath) {
    const norm = criteria.assetPath.replaceAll("\\", "/").toLowerCase();
    const byPath = indexed.find((item) => item.assetPath.toLowerCase() === norm);
    if (byPath) return byPath;
  }
  return indexed.find((item) => item.shaderName === criteria.shaderName) ?? null;
}

export function resolveStaleDir(overridesDir: string): string {
  const trimmed = overridesDir.replace(/[\\/]+$/, "");
  return join(dirname(trimmed), "stale");
}

export async function readStaleShaderIfPresent(overridesDir: string, slug: string): Promise<string | null> {
  try {
    return await Deno.readTextFile(join(resolveStaleDir(overridesDir), `${slug}.shader`));
  } catch {
    return null;
  }
}

export async function writeShaderOverride(options: {
  overridesDir: string;
  slug: string;
  shaderText: string;
  sidecar: ReconstructedShaderSidecar;
}): Promise<{ shaderPath: string; sidecarPath: string }> {
  await Deno.mkdir(options.overridesDir, { recursive: true });
  const shaderPath = join(options.overridesDir, `${options.slug}.shader`);
  const sidecarPath = join(options.overridesDir, `${options.slug}.json`);
  await writeTextAtomic(shaderPath, options.shaderText);
  await writeTextAtomic(sidecarPath, `${JSON.stringify(options.sidecar, null, 2)}\n`);

  const staleDir = resolveStaleDir(options.overridesDir);
  await removeIfExists(join(staleDir, `${options.slug}.shader`));
  await removeIfExists(join(staleDir, `${options.slug}.json`));

  return { shaderPath, sidecarPath };
}
