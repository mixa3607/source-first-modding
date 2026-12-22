import { dirname, join } from "@std/path";
import { removeIfExists, writeTextAtomic } from "../lib/paths.ts";
import type { ProjectShaderInfo } from "./sfm_shader.ts";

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
  } catch (error) {
    if (error instanceof Deno.errors.NotFound) return null;
    throw error;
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
