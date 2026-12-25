import { join } from "@std/path";
import { z } from "zod";
import { findRepoRoot } from "./lib/paths.ts";

const baselineSchema = z.strictObject({
  maxLines: z.number().int().min(100),
  cloneMinLines: z.number().int().min(5),
  cloneMinTokens: z.number().int().min(20),
  fileLineCaps: z.record(z.string(), z.number().int().min(1)),
  clonePairCaps: z.record(z.string(), z.number().int().min(1)),
});

const jscpdReportSchema = z.object({
  duplicates: z.array(
    z.object({
      lines: z.number().int(),
      tokens: z.number().int(),
      firstFile: z.object({ name: z.string(), start: z.number().int(), end: z.number().int() }),
      secondFile: z.object({ name: z.string(), start: z.number().int(), end: z.number().int() }),
    }),
  ),
});

const SOURCE_EXTENSIONS = [".cs", ".ts", ".sh", ".py"];
const IGNORED_PREFIXES = ["extracted/", "vendor/", "research/", "profiles/"];
const CLONE_SCAN_ROOTS = ["tools/dotnet", "tools/deno", "unity-project/template", "mods/mixa3607--SfmMods/src"];
const CLONE_IGNORE_GLOBS = [
  "**/bin/**",
  "**/obj/**",
  "**/node_modules/**",
  "**/.audit/**",
  "**/*.Tests/**",
  "**/test/**",
  "**/*_test.ts",
  "**/*Tests.cs",
  "**/vendor/**",
  "**/extracted/**",
  "**/research/**",
  "**/profiles/**",
].join(",");

function isProductionSourceFile(relPath: string): boolean {
  if (!SOURCE_EXTENSIONS.some((ext) => relPath.endsWith(ext))) return false;
  if (IGNORED_PREFIXES.some((prefix) => relPath.startsWith(prefix))) return false;
  if (
    relPath.includes(".Tests/") ||
    relPath.includes("/test/") ||
    relPath.endsWith("_test.ts") ||
    relPath.endsWith("Tests.cs")
  ) {
    return false;
  }
  return true;
}

function countLines(text: string): number {
  if (text.length === 0) return 0;
  let count = 0;
  for (let i = 0; i < text.length; i++) {
    if (text.charCodeAt(i) === 10) count++;
  }
  return text.endsWith("\n") ? count : count + 1;
}

function canonicalPairKey(a: string, b: string): string {
  const normA = a.replaceAll("\\", "/").replace(/^\.\//, "");
  const normB = b.replaceAll("\\", "/").replace(/^\.\//, "");
  return normA <= normB ? `${normA}::${normB}` : `${normB}::${normA}`;
}

async function listCandidateFiles(repoRoot: string): Promise<string[]> {
  const result = await new Deno.Command("git", {
    args: ["ls-files", "--cached", "--others", "--exclude-standard"],
    cwd: repoRoot,
    stdout: "piped",
    stderr: "piped",
  }).output();
  if (result.code !== 0) {
    throw new Error(`git ls-files failed: ${new TextDecoder().decode(result.stderr).trim()}`);
  }
  const files = new TextDecoder()
    .decode(result.stdout)
    .split(/\r?\n/)
    .map((line) => line.trim())
    .filter((line) => line.length > 0 && isProductionSourceFile(line));
  return [...new Set(files)].sort();
}

const denoDir = import.meta.dirname;
if (!denoDir) {
  throw new Error("hygiene.ts must be executed from a local file path");
}

const repoRoot = await findRepoRoot(denoDir);
const baselinePath = join(repoRoot, "tools", "hygiene-baseline.json");
const baseline = baselineSchema.parse(JSON.parse(await Deno.readTextFile(baselinePath)));

const errors: string[] = [];
const hints: string[] = [];

console.error(`=== file-size ratchet (ceiling=${baseline.maxLines} lines) ===`);
const candidateFiles = await listCandidateFiles(repoRoot);
const seenFiles = new Set<string>();

for (const relPath of candidateFiles) {
  const fullPath = join(repoRoot, relPath);
  let text: string;
  try {
    text = await Deno.readTextFile(fullPath);
  } catch (error) {
    if (error instanceof Deno.errors.NotFound) continue;
    throw error;
  }
  seenFiles.add(relPath);
  const lines = countLines(text);
  const cap = baseline.fileLineCaps[relPath] ?? baseline.maxLines;
  if (lines > cap) {
    const kind = relPath in baseline.fileLineCaps ? `ratchet cap ${cap}` : `ceiling ${baseline.maxLines}`;
    errors.push(`file-size: ${relPath} has ${lines} lines (exceeds ${kind} by +${lines - cap})`);
  } else if (relPath in baseline.fileLineCaps && lines < cap) {
    hints.push(`tighten fileLineCaps: ${relPath} shrunk ${cap} -> ${lines}`);
  }
}

for (const relPath of Object.keys(baseline.fileLineCaps)) {
  if (!seenFiles.has(relPath)) {
    hints.push(`remove deleted/moved entry from fileLineCaps: ${relPath}`);
  }
}

console.error(`=== jscpd clone ratchet (minLines=${baseline.cloneMinLines}, minTokens=${baseline.cloneMinTokens}) ===`);
const scanRoots: string[] = [];
for (const relRoot of CLONE_SCAN_ROOTS) {
  try {
    const stat = await Deno.stat(join(repoRoot, relRoot));
    if (stat.isDirectory) scanRoots.push(relRoot);
  } catch (error) {
    if (!(error instanceof Deno.errors.NotFound)) throw error;
  }
}

const tempOutDir = await Deno.makeTempDir({ prefix: "sfm-jscpd-" });
try {
  const jscpdResult = await new Deno.Command(Deno.execPath(), {
    args: [
      "run",
      "--config",
      join(denoDir, "deno.json"),
      "-A",
      "jscpd",
      "--min-lines",
      String(baseline.cloneMinLines),
      "--min-tokens",
      String(baseline.cloneMinTokens),
      "--format",
      "csharp,typescript,bash,python",
      "--ignore",
      CLONE_IGNORE_GLOBS,
      "--reporters",
      "json",
      "--output",
      tempOutDir,
      "--silent",
      ...scanRoots,
    ],
    cwd: repoRoot,
    stdout: "piped",
    stderr: "piped",
  }).output();
  if (jscpdResult.code !== 0) {
    throw new Error(
      `jscpd failed (exit ${jscpdResult.code}): ${new TextDecoder().decode(jscpdResult.stderr).trim()}`,
    );
  }

  const rawReport = JSON.parse(await Deno.readTextFile(join(tempOutDir, "jscpd-report.json")));
  const report = jscpdReportSchema.parse(rawReport);

  const clonesByPair = new Map<string, typeof report.duplicates>();
  for (const dup of report.duplicates) {
    const key = canonicalPairKey(dup.firstFile.name, dup.secondFile.name);
    const list = clonesByPair.get(key) ?? [];
    list.push(dup);
    clonesByPair.set(key, list);
  }

  for (const [pairKey, dups] of [...clonesByPair.entries()].sort(([a], [b]) => a.localeCompare(b))) {
    const cap = baseline.clonePairCaps[pairKey] ?? 0;
    if (dups.length > cap) {
      for (const dup of dups) {
        errors.push(
          `clone (${dups.length}/${cap}): ${dup.firstFile.name}:${dup.firstFile.start}-${dup.firstFile.end} <-> ` +
            `${dup.secondFile.name}:${dup.secondFile.start}-${dup.secondFile.end} (${dup.lines}L, ${dup.tokens}T)`,
        );
      }
    } else if (pairKey in baseline.clonePairCaps && dups.length < cap) {
      hints.push(`tighten clonePairCaps: ${pairKey} shrunk ${cap} -> ${dups.length}`);
    }
  }

  for (const pairKey of Object.keys(baseline.clonePairCaps)) {
    if (!clonesByPair.has(pairKey)) {
      hints.push(`remove resolved entry from clonePairCaps: ${pairKey}`);
    }
  }
} finally {
  await Deno.remove(tempOutDir, { recursive: true });
}

for (const hint of hints) {
  console.error(`HINT: ${hint}`);
}
for (const err of errors) {
  console.error(`ERROR: ${err}`);
}

console.error(`Hygiene check: ${candidateFiles.length} file(s) scanned, ${errors.length} violation(s).`);
if (errors.length > 0) {
  Deno.exit(1);
}
