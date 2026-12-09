import { dirname, isAbsolute, join, relative, resolve, SEPARATOR } from "@std/path";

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
