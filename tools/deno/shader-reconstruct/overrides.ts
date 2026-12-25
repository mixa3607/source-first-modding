import { dirname, join } from "@std/path";
import { removeIfExists, writeTextAtomic } from "../lib/paths.ts";
import type { ProjectComputeInfo, ProjectShaderInfo } from "./sfm_shader.ts";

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

export interface ReconstructedComputeSidecar {
  computeName: string;
  slug: string;
  guid: string | null;
  assetPath: string | null;
  computeGuid: string;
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
  // Forbid ambiguous name-only fallback when multiple project shaders share ShaderName.
  const byNameMatches = indexed.filter((item) => item.shaderName === criteria.shaderName);
  return byNameMatches.length === 1 ? byNameMatches[0] : null;
}

export function findProjectComputeTarget(
  indexed: readonly ProjectComputeInfo[],
  criteria: { guid?: string | null; assetPath?: string | null; computeName: string },
): ProjectComputeInfo | null {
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
  const byNameMatches = indexed.filter((item) => item.computeName === criteria.computeName);
  return byNameMatches.length === 1 ? byNameMatches[0] : null;
}

export function resolveStaleDir(overridesDir: string): string {
  const trimmed = overridesDir.replace(/[\\/]+$/, "");
  return join(dirname(trimmed), "stale");
}

export function resolveStaleComputesDir(computesOverridesDir: string): string {
  const trimmed = computesOverridesDir.replace(/[\\/]+$/, "");
  return join(dirname(trimmed), "stale-computes");
}

export async function readStaleShaderIfPresent(overridesDir: string, slug: string): Promise<string | null> {
  try {
    return await Deno.readTextFile(join(resolveStaleDir(overridesDir), `${slug}.shader`));
  } catch (error) {
    if (error instanceof Deno.errors.NotFound) return null;
    throw error;
  }
}

export async function readStaleComputeIfPresent(computesOverridesDir: string, slug: string): Promise<string | null> {
  try {
    return await Deno.readTextFile(join(resolveStaleComputesDir(computesOverridesDir), `${slug}.compute`));
  } catch (error) {
    if (error instanceof Deno.errors.NotFound) return null;
    throw error;
  }
}

export async function deriveComputeGuid(seed: string): Promise<string> {
  const data = new TextEncoder().encode(`sfm-reconstructed-compute:${seed}`);
  const digest = new Uint8Array(await crypto.subtle.digest("SHA-256", data));
  return Array.from(digest.slice(0, 16), (b) => b.toString(16).padStart(2, "0")).join("");
}

export function buildComputeMetaContent(computeGuid: string): string {
  return [
    "fileFormatVersion: 2",
    `guid: ${computeGuid}`,
    "ComputeShaderImporter:",
    "  currentAPIMask: 2228228",
    "  userData: ",
    "  assetBundleName: ",
    "  assetBundleVariant: ",
    "",
  ].join("\n");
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

export async function writeComputeOverride(options: {
  overridesDir: string;
  slug: string;
  computeText: string;
  sidecar: ReconstructedComputeSidecar;
}): Promise<{ computePath: string; sidecarPath: string }> {
  await Deno.mkdir(options.overridesDir, { recursive: true });
  const computePath = join(options.overridesDir, `${options.slug}.compute`);
  const sidecarPath = join(options.overridesDir, `${options.slug}.json`);
  await writeTextAtomic(computePath, options.computeText);
  await writeTextAtomic(sidecarPath, `${JSON.stringify(options.sidecar, null, 2)}\n`);

  const staleDir = resolveStaleComputesDir(options.overridesDir);
  await removeIfExists(join(staleDir, `${options.slug}.compute`));
  await removeIfExists(join(staleDir, `${options.slug}.json`));

  return { computePath, sidecarPath };
}
