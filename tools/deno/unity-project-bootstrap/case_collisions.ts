import { ensureDir } from "@std/fs/ensure-dir";
import { walk } from "@std/fs/walk";
import { dirname, join, relative } from "@std/path";
import { exists, isExcluded } from "./fs_ops.ts";

export interface CaseCollisionRemap {
  srcRel: string;
  destRel: string;
  hasMeta: boolean;
  inResources: boolean;
}

export interface CaseCollisionPlan {
  remaps: CaseCollisionRemap[];
  rsyncExcludes: string[];
}

const RSYNC_WILDCARD_PATTERN = /[\\*?[\]]/g;
const UNITY_COMPONENT_BASE_PATTERN = /\b(?:MonoBehaviour|ScriptableObject)\b/;

export function escapeRsyncLiteralPattern(relPosix: string): string {
  return `/${relPosix.replace(RSYNC_WILDCARD_PATTERN, "\\$&")}`;
}

function compareCodePoint(a: string, b: string): number {
  return a < b ? -1 : a > b ? 1 : 0;
}

function splitStemAndExt(fileName: string): { stem: string; ext: string } {
  const dot = fileName.lastIndexOf(".");
  if (dot <= 0) return { stem: fileName, ext: "" };
  return { stem: fileName.slice(0, dot), ext: fileName.slice(dot) };
}

function escapeRegExp(value: string): string {
  return value.replace(/[.*+?^${}()|[\]\\]/g, "\\$&");
}

async function csKeepPriority(srcDir: string, relPosix: string): Promise<number> {
  const fileName = relPosix.split("/").pop() ?? relPosix;
  const { stem } = splitStemAndExt(fileName);
  try {
    const text = await Deno.readTextFile(join(srcDir, relPosix));
    const exactClassRx = new RegExp(`\\bclass\\s+${escapeRegExp(stem)}\\b`);
    if (exactClassRx.test(text) && UNITY_COMPONENT_BASE_PATTERN.test(text)) {
      return 0;
    }
    const exactTypeRx = new RegExp(`\\b(?:class|struct|interface|enum|record)\\s+${escapeRegExp(stem)}\\b`);
    if (exactTypeRx.test(text)) {
      return 1;
    }
  } catch {
    // Fall back to deterministic code-point ordering if unreadable.
  }
  return 2;
}

async function rankCollidingPaths(srcDir: string, paths: readonly string[]): Promise<string[]> {
  const allCs = paths.every((p) => p.toLowerCase().endsWith(".cs"));
  if (!allCs) {
    return [...paths].sort(compareCodePoint);
  }
  const scored = await Promise.all(
    paths.map(async (rel) => ({ rel, priority: await csKeepPriority(srcDir, rel) })),
  );
  scored.sort((a, b) => a.priority - b.priority || compareCodePoint(a.rel, b.rel));
  return scored.map((entry) => entry.rel);
}

function allocateDisambiguatedRel(relPosix: string, occupiedLower: Set<string>): string {
  const slash = relPosix.lastIndexOf("/");
  const dirPrefix = slash >= 0 ? relPosix.slice(0, slash + 1) : "";
  const fileName = slash >= 0 ? relPosix.slice(slash + 1) : relPosix;
  const { stem, ext } = splitStemAndExt(fileName);

  for (let index = 2;; index++) {
    const candidate = `${dirPrefix}${stem}__case${index}${ext}`;
    const candidateLower = candidate.toLowerCase();
    if (!occupiedLower.has(candidateLower)) {
      occupiedLower.add(candidateLower);
      return candidate;
    }
  }
}

function isUnderResources(relPosix: string): boolean {
  const lower = relPosix.toLowerCase();
  return lower.startsWith("resources/") || lower.includes("/resources/");
}

/**
 * Scans a case-sensitive source tree (WSL ext4) for files whose paths collide when copied onto a
 * case-insensitive destination (Windows NTFS). Keeps the highest-priority path in-place and assigns
 * deterministic `__case<N>` filenames (with `.meta` preserved) to colliding siblings.
 */
export async function planCaseCollisionRemaps(
  srcDir: string,
  excludeMatchers: readonly RegExp[] = [],
): Promise<CaseCollisionPlan> {
  if (!(await exists(srcDir))) {
    return { remaps: [], rsyncExcludes: [] };
  }

  const metaPaths = new Set<string>();
  const assetGroups = new Map<string, string[]>();
  const occupiedLower = new Set<string>();

  for await (const entry of walk(srcDir, { includeDirs: false })) {
    const rel = relative(srcDir, entry.path).replaceAll("\\", "/");
    if (rel.toLowerCase().endsWith(".meta")) {
      metaPaths.add(rel);
      continue;
    }
    if (excludeMatchers.length > 0 && isExcluded(rel, excludeMatchers)) {
      continue;
    }
    const lower = rel.toLowerCase();
    occupiedLower.add(lower);
    const group = assetGroups.get(lower);
    if (group) {
      group.push(rel);
    } else {
      assetGroups.set(lower, [rel]);
    }
  }

  const collidingKeys = Array.from(assetGroups.entries())
    .filter(([, paths]) => paths.length > 1)
    .map(([key]) => key)
    .sort(compareCodePoint);

  const remaps: CaseCollisionRemap[] = [];
  const rsyncExcludes: string[] = [];

  for (const key of collidingKeys) {
    const ranked = await rankCollidingPaths(srcDir, assetGroups.get(key)!);
    for (const srcRel of ranked.slice(1)) {
      const destRel = allocateDisambiguatedRel(srcRel, occupiedLower);
      const hasMeta = metaPaths.has(`${srcRel}.meta`);
      remaps.push({
        srcRel,
        destRel,
        hasMeta,
        inResources: isUnderResources(srcRel),
      });
      rsyncExcludes.push(escapeRsyncLiteralPattern(srcRel));
      if (hasMeta) {
        rsyncExcludes.push(escapeRsyncLiteralPattern(`${srcRel}.meta`));
      }
    }
  }

  return { remaps, rsyncExcludes };
}

export async function copyFileIfChanged(srcPath: string, destPath: string): Promise<void> {
  if (await exists(destPath)) {
    const [srcStat, destStat] = await Promise.all([Deno.stat(srcPath), Deno.stat(destPath)]);
    if (srcStat.size === destStat.size) {
      const [srcBytes, destBytes] = await Promise.all([Deno.readFile(srcPath), Deno.readFile(destPath)]);
      let identical = true;
      for (let i = 0; i < srcBytes.length; i++) {
        if (srcBytes[i] !== destBytes[i]) {
          identical = false;
          break;
        }
      }
      if (identical) return;
    }
  }
  await ensureDir(dirname(destPath));
  await Deno.copyFile(srcPath, destPath);
}

export async function applyCaseCollisionRemaps(
  srcDir: string,
  destDir: string,
  remaps: readonly CaseCollisionRemap[],
  dryRun: boolean,
): Promise<number> {
  if (dryRun) return remaps.length;
  for (const remap of remaps) {
    await copyFileIfChanged(join(srcDir, remap.srcRel), join(destDir, remap.destRel));
    if (remap.hasMeta) {
      await copyFileIfChanged(join(srcDir, `${remap.srcRel}.meta`), join(destDir, `${remap.destRel}.meta`));
    }
  }
  return remaps.length;
}
