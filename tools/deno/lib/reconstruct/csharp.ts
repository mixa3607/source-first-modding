import { walk } from "@std/fs/walk";
import { join, resolve } from "@std/path";
import { memoizeAsync } from "../cache.ts";
import { isWithin, toPosix, tryResolveFileWithin } from "../paths.ts";
import { formatLines } from "./text.ts";
import { splitTopLevel, stripGenericArguments } from "./types.ts";

export type CSharpReference = ReturnType<typeof createCSharpReference>;

const safeRelativeFileQuery = /^[A-Za-z0-9_][A-Za-z0-9_.`/-]*$/;

function isSafeRelativeFileQuery(fileQuery: string): boolean {
  if (!safeRelativeFileQuery.test(fileQuery)) return false;
  if (fileQuery.includes("..") || fileQuery.includes("//")) return false;
  if (fileQuery.endsWith("/") || fileQuery.endsWith(".")) return false;
  return true;
}

export function createCSharpReference(root: string) {
  const loadIndex = memoizeAsync(async () => {
    const files: { path: string; lower: string }[] = [];
    for await (const entry of walk(root, { includeDirs: false, followSymlinks: false })) {
      if (!entry.isFile || !entry.path.toLowerCase().endsWith(".cs")) continue;
      files.push({ path: entry.path, lower: toPosix(entry.path).toLowerCase() });
    }
    files.sort((a, b) => a.path.localeCompare(b.path));
    return files;
  }, () => "index");

  function findTypeSource(namespace: string, typeName: string): Promise<string | null> {
    const outerName = stripGenericArguments(splitTopLevel(typeName, ".")[0] ?? typeName);
    const segments = namespace ? namespace.split(".") : [];
    return tryResolveFileWithin(root, join(root, ...segments, `${outerName}.cs`));
  }

  async function lookup(query: string): Promise<string> {
    const lineMatch = query.match(/^(.+?)(?:\.cs)?:(\d+)$/);
    const fileQuery = toPosix(lineMatch ? lineMatch[1] : query.replace(/\.cs$/i, ""));
    const targetLine = lineMatch ? Math.max(1, Number(lineMatch[2]) - 20) : 1;

    if (isSafeRelativeFileQuery(fileQuery)) {
      const candidates = [fileQuery];
      if (!fileQuery.includes("/") && fileQuery.includes(".")) candidates.push(fileQuery.replaceAll(".", "/"));
      for (const candidate of candidates) {
        const candidatePath = resolve(root, `${candidate}.cs`);
        if (!isWithin(root, candidatePath)) continue;
        const file = await tryResolveFileWithin(root, candidatePath);
        if (file) return await excerpt(file, targetLine);
      }

      const suffix = fileQuery.includes("/") ? `/${fileQuery}` : `/${fileQuery.split(".").at(-1)}`;
      const normalizedSuffix = `${suffix.toLowerCase()}.cs`;
      const match = (await loadIndex()).find((entry) => entry.lower.endsWith(normalizedSuffix));
      if (match) {
        const file = await tryResolveFileWithin(root, match.path);
        if (file) return await excerpt(file, targetLine);
      }
    }

    const result = await new Deno.Command("rg", {
      args: ["--no-config", "-F", "-n", "-m", "3", "--max-columns", "240", "-g", "*.cs", "--", query, root],
      clearEnv: true,
      stdout: "piped",
      stderr: "piped",
    }).output();
    const decoder = new TextDecoder();
    if (result.code > 1) throw new Error(decoder.decode(result.stderr).trim());
    const lines = decoder.decode(result.stdout).split("\n").filter(Boolean).slice(0, 40);
    if (lines.length === 0) return `No C# matches for '${query}'.`;
    return `Matches under ${root}:\n${lines.map((line) => line.replace(`${root}/`, "")).join("\n")}`;
  }

  return { root, findTypeSource, lookup };
}

async function excerpt(file: string, targetLine: number): Promise<string> {
  return `File: ${file}\n${formatLines(await Deno.readTextFile(file), targetLine, 160)}`;
}
