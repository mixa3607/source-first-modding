import { extname, join, resolve } from "@std/path";

const ALLOWED_INCLUDE_EXTS = new Set([".cginc", ".hlsl", ".glslinc"]);

export interface UnityIncludeRoots {
  cgIncludes: string | null;
  packageRoots: Map<string, string>;
}

function toHostPath(p: string): string {
  const m = p.match(/^([A-Za-z]):[\\/](.*)$/);
  if (m && Deno.build.os === "linux") {
    return `/mnt/${m[1].toLowerCase()}/${m[2].replaceAll("\\", "/")}`;
  }
  return p;
}

async function dirExists(p: string): Promise<boolean> {
  try {
    return (await Deno.stat(p)).isDirectory;
  } catch {
    return false;
  }
}

export async function resolveUnityIncludeDirs(
  unityDir: string | null,
  unityProjectDir: string | null,
): Promise<UnityIncludeRoots> {
  const packageRoots = new Map<string, string>();
  let cgIncludes: string | null = null;
  let unityDataDir: string | null = null;

  if (unityDir) {
    const hostUnity = toHostPath(unityDir);
    const dataCandidate = join(hostUnity, "Editor", "Data");
    unityDataDir = (await dirExists(dataCandidate)) ? dataCandidate : hostUnity;
    const cg1 = join(unityDataDir, "CGIncludes");
    const cg2 = join(unityDataDir, "Resources", "CGIncludes");
    if (await dirExists(cg1)) cgIncludes = cg1;
    else if (await dirExists(cg2)) cgIncludes = cg2;
  }

  async function scanPackages(dir: string, stripAtVersion: boolean) {
    if (!(await dirExists(dir))) return;
    try {
      for await (const entry of Deno.readDir(dir)) {
        if (!entry.isDirectory) continue;
        const name = stripAtVersion && entry.name.includes("@")
          ? entry.name.slice(0, entry.name.indexOf("@"))
          : entry.name;
        if (
          name.startsWith("com.unity.render-pipelines.") ||
          name === "com.unity.postprocessing" ||
          name === "com.unity.textmeshpro" ||
          name === "com.unity.shadergraph"
        ) {
          if (!packageRoots.has(name)) {
            packageRoots.set(name, join(dir, entry.name));
          }
        }
      }
    } catch {
      // Ignore unreadable package cache
    }
  }

  if (unityProjectDir) {
    const hostProj = toHostPath(unityProjectDir);
    await scanPackages(join(hostProj, "Packages"), false);
    await scanPackages(join(hostProj, "Library", "PackageCache"), true);
  }
  if (unityDataDir) {
    await scanPackages(join(unityDataDir, "Resources", "PackageManager", "BuiltInPackages"), false);
  }

  return { cgIncludes, packageRoots };
}

export async function resolveSafeIncludeFile(
  rawPath: string,
  roots: UnityIncludeRoots,
): Promise<{ ok: true; fullPath: string } | { ok: false; error: string }> {
  const norm = rawPath.replaceAll("\\", "/").replace(/^\/+/, "");
  if (!norm || norm.split("/").some((seg) => seg === ".." || seg === ".")) {
    return { ok: false, error: `Invalid include path '${rawPath}'.` };
  }
  const ext = extname(norm).toLowerCase();
  if (!ALLOWED_INCLUDE_EXTS.has(ext)) {
    return {
      ok: false,
      error: `Only shader include files (${[...ALLOWED_INCLUDE_EXTS].join(", ")}) may be read (got '${rawPath}').`,
    };
  }

  let baseDir: string | null = null;
  let relPath = norm;
  if (norm.startsWith("Packages/")) {
    const rest = norm.slice("Packages/".length);
    const slash = rest.indexOf("/");
    if (slash <= 0) return { ok: false, error: `Invalid Packages/ include path '${rawPath}'.` };
    const pkgName = rest.slice(0, slash);
    relPath = rest.slice(slash + 1);
    baseDir = roots.packageRoots.get(pkgName) ?? null;
    if (!baseDir) {
      return {
        ok: false,
        error: `Package '${pkgName}' not available (available packages: ${
          [...roots.packageRoots.keys()].sort().join(", ") || "(none)"
        }).`,
      };
    }
  } else {
    baseDir = roots.cgIncludes;
    if (!baseDir) {
      return { ok: false, error: "Unity CGIncludes directory is not configured." };
    }
  }

  const candidate = resolve(baseDir, relPath);
  const resolvedBase = resolve(baseDir);
  if (!candidate.startsWith(`${resolvedBase}/`)) {
    return { ok: false, error: `Path '${rawPath}' escapes allowed include root.` };
  }
  try {
    const realBase = await Deno.realPath(resolvedBase);
    const realTarget = await Deno.realPath(candidate);
    if (!realTarget.startsWith(`${realBase}/`)) {
      return { ok: false, error: `Path '${rawPath}' escapes allowed include root via symlink.` };
    }
    return { ok: true, fullPath: realTarget };
  } catch {
    return { ok: false, error: `Include file '${rawPath}' not found.` };
  }
}

export async function readUnityIncludeFile(
  rawPath: string,
  offset: number,
  limit: number,
  roots: UnityIncludeRoots,
): Promise<string> {
  const resolved = await resolveSafeIncludeFile(rawPath, roots);
  if (!resolved.ok) return resolved.error;

  const text = await Deno.readTextFile(resolved.fullPath);
  const lines = text.split(/\r?\n/);
  const startIdx = Math.max(0, offset - 1);
  const endIdx = Math.min(lines.length, startIdx + limit);
  const numbered = lines.slice(startIdx, endIdx).map((l, i) => `${startIdx + i + 1}: ${l}`);
  const header = `// ${rawPath} (lines ${startIdx + 1}-${endIdx} of ${lines.length})`;
  return `${header}\n${numbered.join("\n")}`;
}
