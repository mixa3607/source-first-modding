import { ensureDir } from "@std/fs/ensure-dir";
import { dirname, isAbsolute, join, relative, resolve, SEPARATOR } from "@std/path";
import { z } from "zod";

export const relativePathSchema = z
  .string()
  .trim()
  .min(1)
  .refine(
    (value) =>
      !value.startsWith("/") &&
      !value.includes("\\") &&
      !value.split("/").some((part) => part === "" || part === "." || part === ".."),
    "Expected a normalized relative path without '..'",
  );

export function toPosix(path: string): string {
  return path.replaceAll("\\", "/");
}

export function isWindowsDrivePath(path: string): boolean {
  return /^[A-Za-z]:[\\/]/.test(path) || path.startsWith("\\\\");
}

/**
 * Resolves a host path on Linux/WSL (converting Windows drive/UNC paths via `wslpath -u`,
 * falling back to `/mnt/<drive>/...` if `wslpath` is unavailable) and resolves relative paths
 * against `baseDir` when provided.
 */
export async function toHostPath(path: string, baseDir?: string): Promise<string> {
  if (Deno.build.os === "linux" && isWindowsDrivePath(path)) {
    try {
      const result = await new Deno.Command("wslpath", {
        args: ["-u", path],
        stdin: "null",
        stdout: "piped",
        stderr: "null",
      }).output();
      if (result.code === 0) {
        const converted = new TextDecoder().decode(result.stdout).trim();
        if (converted) return converted;
      }
    } catch {
      // Fall back to /mnt/<drive>/ when wslpath is unavailable (e.g. pure Linux unit tests)
    }
    const drive = path.match(/^([A-Za-z]):[\\/](.*)$/);
    if (drive) {
      return `/mnt/${drive[1].toLowerCase()}/${drive[2].replaceAll("\\", "/")}`;
    }
  }
  return baseDir && !isAbsolute(path) ? resolve(baseDir, path) : path;
}

export function isWithin(root: string, path: string): boolean {
  const child = relative(resolve(root), resolve(path));
  return child !== "" && child !== ".." && !child.startsWith(`..${SEPARATOR}`) && !isAbsolute(child);
}

export async function assertFileExists(path: string): Promise<void> {
  const info = await Deno.stat(path);
  if (!info.isFile) {
    throw new Error(`Expected a regular file: ${path}`);
  }
}

export async function assertFileWithin(root: string, path: string): Promise<string> {
  const realRoot = await Deno.realPath(root);
  const resolved = resolve(path);
  const info = await Deno.lstat(resolved);
  if (!info.isFile) {
    throw new Error(`Expected a regular file without symbolic links: ${path}`);
  }
  const real = await Deno.realPath(resolved);
  if (!isWithin(realRoot, real)) {
    throw new Error(`Path escapes ${realRoot}: ${path}`);
  }
  return real;
}

export async function tryResolveFileWithin(root: string, path: string): Promise<string | null> {
  if (!isWithin(root, path)) {
    throw new Error(`Path escapes ${resolve(root)}: ${path}`);
  }
  try {
    const info = await Deno.lstat(path);
    if (info.isSymlink) {
      throw new Error(`Expected a regular file without symbolic links: ${path}`);
    }
    if (!info.isFile) return null;
    const real = await Deno.realPath(path);
    const realRoot = await Deno.realPath(root);
    if (!isWithin(realRoot, real)) {
      throw new Error(`Path escapes ${realRoot}: ${path}`);
    }
    return real;
  } catch (error) {
    if (error instanceof Deno.errors.NotFound) return null;
    throw error;
  }
}

export async function readFileWithin(root: string, path: string): Promise<string> {
  const real = await assertFileWithin(root, path);
  return await Deno.readTextFile(real);
}

export async function findRepoRoot(startDirectory: string): Promise<string> {
  let current = resolve(startDirectory);
  while (true) {
    try {
      await assertFileExists(join(current, "game.yaml"));
      return current;
    } catch (error) {
      if (!(error instanceof Deno.errors.NotFound)) throw error;
    }
    const parent = dirname(current);
    if (parent === current) {
      throw new Error(`Could not locate game.yaml above ${startDirectory}`);
    }
    current = parent;
  }
}

export async function createExclusiveDir(parent: string, name: string): Promise<string> {
  if (name === "" || name === "." || name === ".." || ["/", "\\", "\0"].some((part) => name.includes(part))) {
    throw new Error(`Invalid directory name: ${JSON.stringify(name)}`);
  }
  await Deno.mkdir(parent, { recursive: true });
  const directory = resolve(parent, name);
  if (!isWithin(resolve(parent), directory)) throw new Error(`Directory escapes its parent: ${name}`);
  await Deno.mkdir(directory);
  return directory;
}

export async function writeNewText(path: string, text: string): Promise<void> {
  await Deno.writeTextFile(path, text, { createNew: true });
}

export async function writeTextAtomic(
  path: string,
  text: string,
  options: { mode?: number; ensureParent?: boolean } = {},
): Promise<void> {
  if (options.ensureParent) {
    await ensureDir(dirname(path));
  }
  const temporaryPath = `${path}.${crypto.randomUUID()}.tmp`;
  try {
    await Deno.writeTextFile(temporaryPath, text, options.mode !== undefined ? { mode: options.mode } : undefined);
    await Deno.rename(temporaryPath, path);
  } catch (error) {
    await removeIfExists(temporaryPath).catch(() => {});
    throw error;
  }
}

export async function removeIfExists(path: string, options?: Deno.RemoveOptions): Promise<void> {
  try {
    await Deno.remove(path, options);
  } catch (error) {
    if (!(error instanceof Deno.errors.NotFound)) throw error;
  }
}

export async function copyFileNew(source: string, destination: string, confinedRoot?: string): Promise<void> {
  const verified = confinedRoot
    ? await assertFileWithin(confinedRoot, source)
    : (await assertFileExists(source), source);
  await Deno.writeFile(destination, await Deno.readFile(verified), { createNew: true });
}

export function sanitizeName(value: string, maxLength = 80): string {
  const cleaned = value.replaceAll(/[^A-Za-z0-9._-]+/g, "_").replaceAll(/^[._]+|[._]+$/g, "");
  return (cleaned || "task").slice(0, maxLength);
}
