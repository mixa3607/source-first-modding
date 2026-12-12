import { ensureDir } from "@std/fs/ensure-dir";
import { walk } from "@std/fs/walk";
import { basename, dirname, join, relative, resolve } from "@std/path";
import { parse as parseYaml } from "@std/yaml";
import { z } from "zod";

const relativePath = z
  .string()
  .trim()
  .min(1)
  .refine(
    (value) =>
      !value.startsWith("/") &&
      !value.includes("\\") &&
      !value.split("/").some((part) => part === "" || part === "." || part === ".."),
    "Expected a normalized relative path",
  );

const relativePathOrRoot = z
  .string()
  .trim()
  .refine(
    (value) =>
      value === "" ||
      (!value.startsWith("/") &&
        !value.includes("\\") &&
        !value.split("/").some((part) => part === "" || part === "." || part === "..")),
    "Expected a normalized relative path or empty string",
  );

const sha256HexSchema = z.string().trim().regex(/^[0-9a-f]{64}$/, "Expected lowercase 64-char SHA-256 hex");
const gitCommitSchema = z.string().trim().regex(/^[0-9a-f]{40}$/, "Expected pinned 40-char lowercase Git commit SHA");

const fileEntrySchema = z.strictObject({
  url: z.url({ protocol: /^https?$/ }),
  sha256: sha256HexSchema,
  dest: relativePath,
});

const extractMappingSchema = z.strictObject({
  from: relativePath,
  to: relativePathOrRoot,
});

const archiveEntrySchema = z.strictObject({
  url: z.url({ protocol: /^https?$/ }),
  sha256: sha256HexSchema,
  extract: z.array(extractMappingSchema).min(1),
});

const gitSourceSchema = z.strictObject({
  url: z.string().trim().min(1).refine(
    (value) => /^https?:\/\//.test(value) || /^file:\/\//.test(value),
    "Expected an http(s):// or file:// Git repository URL",
  ),
  commit: gitCommitSchema,
  paths: z.array(extractMappingSchema).min(1),
});

export const pluginSchema = z.strictObject({
  name: z.string().trim().regex(/^[a-z0-9][a-z0-9._-]*$/),
  version: z.string().trim().min(1),
  source: z.string().trim().min(1).optional(),
  files: z.array(fileEntrySchema).optional(),
  archives: z.array(archiveEntrySchema).optional(),
  git: gitSourceSchema.optional(),
}).refine(
  (plugin) => (plugin.files?.length ?? 0) > 0 || (plugin.archives?.length ?? 0) > 0 || plugin.git !== undefined,
  { message: "Plugin must declare at least one of 'files', 'archives', or 'git'" },
);

export const manifestSchema = z.strictObject({
  plugins: z.array(pluginSchema).default([]),
});

export type PluginSpec = z.infer<typeof pluginSchema>;
export type PluginsManifest = z.infer<typeof manifestSchema>;

interface PluginStamp {
  schemaVersion: 1;
  specSha256: string;
  files: Record<string, string>;
}

const STAMP_FILE = ".sfm-plugin-stamp.json";

const EXTRACT_ZIP_PYTHON = `
import json, os, pathlib, sys, zipfile

archive_path = pathlib.Path(sys.argv[1])
work_dir = pathlib.Path(sys.argv[2]).resolve()
mappings = json.loads(sys.argv[3])

def is_safe_member(name: str) -> bool:
    norm = name.replace("\\\\", "/")
    if norm.startswith("/") or norm.startswith(".."):
        return False
    parts = [p for p in norm.split("/") if p != ""]
    return all(p not in (".", "..") for p in parts)

def is_symlink(info: zipfile.ZipInfo) -> bool:
    mode = (info.external_attr >> 16) & 0o170000
    return mode == 0o120000

with zipfile.ZipFile(archive_path, "r") as zf:
    infos = zf.infolist()
    for info in infos:
        if not is_safe_member(info.filename):
            raise SystemExit(f"Refusing unsafe archive member path: {info.filename!r}")
        if is_symlink(info):
            raise SystemExit(f"Refusing symlink archive member: {info.filename!r}")

    for mapping in mappings:
        src = mapping["from"].rstrip("/")
        dst = mapping["to"].rstrip("/")
        matched = 0
        for info in infos:
            if info.is_dir():
                continue
            member = info.filename.replace("\\\\", "/").lstrip("./")
            if member == src:
                rel_out = dst if dst else pathlib.PurePosixPath(member).name
            elif member.startswith(src + "/"):
                tail = member[len(src) + 1:]
                rel_out = f"{dst}/{tail}" if dst else tail
            else:
                continue

            target = (work_dir / rel_out).resolve()
            try:
                target.relative_to(work_dir)
            except ValueError:
                raise SystemExit(f"Extracted path escapes staging directory: {rel_out!r}")

            target.parent.mkdir(parents=True, exist_ok=True)
            with zf.open(info, "r") as r, open(target, "wb") as w:
                w.write(r.read())
            matched += 1

        if matched == 0:
            raise SystemExit(f"Archive mapping 'from: {src}' matched 0 files in {archive_path.name}")
`;

export async function sha256Hex(bytes: Uint8Array): Promise<string> {
  const copy = new Uint8Array(bytes.byteLength);
  copy.set(bytes);
  const digest = await crypto.subtle.digest("SHA-256", copy);
  return Array.from(new Uint8Array(digest), (b) => b.toString(16).padStart(2, "0")).join("");
}

async function computeSpecHash(plugin: PluginSpec): Promise<string> {
  const canonical = JSON.stringify({
    name: plugin.name,
    version: plugin.version,
    files: plugin.files ?? [],
    archives: plugin.archives ?? [],
    git: plugin.git ?? null,
  });
  return await sha256Hex(new TextEncoder().encode(canonical));
}

async function fetchWithRetry(url: string, attempts = 3): Promise<Uint8Array<ArrayBuffer>> {
  let lastError: unknown;
  for (let i = 1; i <= attempts; i++) {
    try {
      const response = await fetch(url);
      if (!response.ok) {
        throw new Error(`HTTP ${response.status} ${response.statusText} for ${url}`);
      }
      return new Uint8Array(await response.arrayBuffer());
    } catch (error) {
      lastError = error;
      if (i < attempts) await new Promise((r) => setTimeout(r, 1000 * i));
    }
  }
  throw lastError;
}

async function runCheckedCommand(command: string, args: string[], cwd?: string): Promise<void> {
  const cmd = new Deno.Command(command, {
    args,
    cwd,
    stdin: "null",
    stdout: "piped",
    stderr: "piped",
  });
  const out = await cmd.output();
  if (!out.success) {
    const stderr = new TextDecoder().decode(out.stderr).trim();
    const stdout = new TextDecoder().decode(out.stdout).trim();
    throw new Error(`${command} ${args.join(" ")} failed (exit ${out.code}): ${stderr || stdout || "(no output)"}`);
  }
}

function assertInsideDir(rootDir: string, targetPath: string, label: string): string {
  const resolvedRoot = resolve(rootDir);
  const resolvedTarget = resolve(targetPath);
  const rel = relative(resolvedRoot, resolvedTarget);
  if (rel === "" || rel.startsWith("..") || rel.includes("\\")) {
    throw new Error(`${label} escapes target directory: '${targetPath}'`);
  }
  return resolvedTarget;
}

async function copyFileOrTree(srcPath: string, destPath: string, stagingRoot: string): Promise<void> {
  const info = await Deno.lstat(srcPath);
  if (info.isSymlink) {
    throw new Error(`Refusing symlink in fetched source: '${srcPath}'`);
  }
  if (info.isFile) {
    const resolvedDest = resolve(destPath) === resolve(stagingRoot) ? join(stagingRoot, basename(srcPath)) : destPath;
    const safeDest = assertInsideDir(stagingRoot, resolvedDest, "Extracted destination");
    await ensureDir(dirname(safeDest));
    await Deno.copyFile(srcPath, safeDest);
    return;
  }
  if (!info.isDirectory) {
    throw new Error(`Unsupported file type in fetched source: '${srcPath}'`);
  }

  let copied = 0;
  for await (const entry of walk(srcPath, { includeDirs: false, followSymlinks: false })) {
    if (entry.isSymlink) {
      throw new Error(`Refusing symlink inside fetched tree: '${entry.path}'`);
    }
    const rel = relative(srcPath, entry.path).replaceAll("\\", "/");
    if (rel === ".git" || rel.startsWith(".git/")) continue;
    const outFile = assertInsideDir(stagingRoot, join(destPath, rel), "Extracted destination");
    await ensureDir(dirname(outFile));
    await Deno.copyFile(entry.path, outFile);
    copied++;
  }
  if (copied === 0) {
    throw new Error(`No files found under fetched directory: '${srcPath}'`);
  }
}

async function isPluginInstalledAndVerified(plugin: PluginSpec, pluginDir: string): Promise<boolean> {
  const hasRichSources = (plugin.archives?.length ?? 0) > 0 || plugin.git !== undefined;
  if (!hasRichSources && plugin.files) {
    for (const file of plugin.files) {
      const target = join(pluginDir, file.dest);
      try {
        const existing = await Deno.readFile(target);
        if ((await sha256Hex(existing)) !== file.sha256) return false;
      } catch {
        return false;
      }
    }
    return true;
  }

  try {
    const rawStamp = await Deno.readTextFile(join(pluginDir, STAMP_FILE));
    const stamp = JSON.parse(rawStamp) as PluginStamp;
    if (stamp.schemaVersion !== 1) return false;
    if (stamp.specSha256 !== (await computeSpecHash(plugin))) return false;
    const entries = Object.entries(stamp.files);
    if (entries.length === 0) return false;
    for (const [relPath, expectedHash] of entries) {
      const target = assertInsideDir(pluginDir, join(pluginDir, relPath), "Stamped file");
      const bytes = await Deno.readFile(target);
      if ((await sha256Hex(bytes)) !== expectedHash) return false;
    }
    return true;
  } catch {
    return false;
  }
}

async function writePluginStamp(plugin: PluginSpec, stagingDir: string): Promise<void> {
  const files: Record<string, string> = {};
  for await (const entry of walk(stagingDir, { includeDirs: false, followSymlinks: false })) {
    const rel = relative(stagingDir, entry.path).replaceAll("\\", "/");
    if (rel === STAMP_FILE) continue;
    files[rel] = await sha256Hex(await Deno.readFile(entry.path));
  }
  const stamp: PluginStamp = {
    schemaVersion: 1,
    specSha256: await computeSpecHash(plugin),
    files: Object.fromEntries(Object.entries(files).sort(([a], [b]) => a.localeCompare(b))),
  };
  await Deno.writeTextFile(join(stagingDir, STAMP_FILE), JSON.stringify(stamp, null, 2) + "\n");
}

export interface FetchPluginsOptions {
  baseDir: string;
  manifestPath?: string;
  installRoot?: string;
  log?: (message: string) => void;
}

export async function fetchPlugins(options: FetchPluginsOptions): Promise<void> {
  const baseDir = resolve(options.baseDir);
  const manifestPath = options.manifestPath ?? join(baseDir, "plugins.yaml");
  const installRoot = options.installRoot ?? join(baseDir, "install");
  const log = options.log ?? ((msg: string) => console.log(msg));

  const raw = parseYaml(await Deno.readTextFile(manifestPath));
  const manifest = manifestSchema.parse(raw ?? { plugins: [] });

  if (manifest.plugins.length === 0) {
    log("No external Unity plugins configured in plugins.yaml.");
    return;
  }

  for (const plugin of manifest.plugins) {
    const pluginDir = join(installRoot, plugin.name);
    if (await isPluginInstalledAndVerified(plugin, pluginDir)) {
      log(`${plugin.name} ${plugin.version}: already installed and verified in ${pluginDir}`);
      continue;
    }

    const tempRoot = await Deno.makeTempDir({ dir: baseDir, prefix: `.fetch.${plugin.name}.` });
    const stageDir = join(tempRoot, "stage");
    await ensureDir(stageDir);
    try {
      for (const file of plugin.files ?? []) {
        log(`Downloading ${plugin.name} ${plugin.version} (${file.dest})...`);
        const bytes = await fetchWithRetry(file.url);
        const actual = await sha256Hex(bytes);
        if (actual !== file.sha256) {
          throw new Error(
            `SHA-256 mismatch for ${plugin.name}/${file.dest}: expected ${file.sha256}, got ${actual}`,
          );
        }
        const staged = assertInsideDir(stageDir, join(stageDir, file.dest), "File destination");
        await ensureDir(dirname(staged));
        await Deno.writeFile(staged, bytes);
      }

      for (const [idx, archive] of (plugin.archives ?? []).entries()) {
        log(`Downloading archive for ${plugin.name} ${plugin.version} (${archive.url})...`);
        const bytes = await fetchWithRetry(archive.url);
        const actual = await sha256Hex(bytes);
        if (actual !== archive.sha256) {
          throw new Error(
            `SHA-256 mismatch for ${plugin.name} archive[${idx}]: expected ${archive.sha256}, got ${actual}`,
          );
        }
        const archivePath = join(tempRoot, `archive-${idx}.zip`);
        await Deno.writeFile(archivePath, bytes);
        await runCheckedCommand("python3", [
          "-c",
          EXTRACT_ZIP_PYTHON,
          archivePath,
          stageDir,
          JSON.stringify(archive.extract),
        ]);
      }

      if (plugin.git) {
        log(`Fetching pinned Git repo for ${plugin.name} ${plugin.version} (${plugin.git.commit.slice(0, 10)})...`);
        const repoDir = join(tempRoot, "git-repo");
        await ensureDir(repoDir);
        await runCheckedCommand("git", ["init", "-q"], repoDir);
        await runCheckedCommand("git", ["remote", "add", "origin", plugin.git.url], repoDir);
        await runCheckedCommand("git", ["fetch", "--depth", "1", "origin", plugin.git.commit], repoDir);
        await runCheckedCommand("git", ["checkout", "-q", "FETCH_HEAD"], repoDir);

        for (const mapping of plugin.git.paths) {
          const srcPath = assertInsideDir(repoDir, join(repoDir, mapping.from), "Git source path");
          const destPath = mapping.to === "" ? stageDir : join(stageDir, mapping.to);
          await copyFileOrTree(srcPath, destPath, stageDir);
        }
      }

      const hasRichSources = (plugin.archives?.length ?? 0) > 0 || plugin.git !== undefined;
      if (hasRichSources) {
        await writePluginStamp(plugin, stageDir);
      }

      await ensureDir(installRoot);
      await Deno.remove(pluginDir, { recursive: true }).catch((error) => {
        if (!(error instanceof Deno.errors.NotFound)) throw error;
      });
      await Deno.rename(stageDir, pluginDir);
      log(`Installed ${plugin.name} ${plugin.version} in ${pluginDir}`);
    } finally {
      await Deno.remove(tempRoot, { recursive: true }).catch(() => {});
    }
  }
}

if (import.meta.main) {
  await fetchPlugins({ baseDir: import.meta.dirname! });
}
