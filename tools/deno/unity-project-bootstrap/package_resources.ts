import { ensureDir } from "@std/fs/ensure-dir";
import { walk } from "@std/fs/walk";
import type { Logger } from "@std/log";
import { dirname, globToRegExp, isAbsolute, join, relative, resolve } from "@std/path";
import type { UnityBootstrapConfig, UnpackPackageResourceSpec } from "./config.ts";
import { ensureFolderMetaTree, exists } from "./fs_ops.ts";

export interface UnpackUnityPackageResult {
  packageFile: string;
  includePrefix: string;
  filesWritten: number;
  metasWritten: number;
  dirsCreated: number;
}

interface TarFileEntry {
  name: string;
  data: Uint8Array;
}

interface PackageAssetBucket {
  pathname?: string;
  asset?: Uint8Array;
  meta?: Uint8Array;
}

const textDecoder = new TextDecoder();

function readCString(bytes: Uint8Array, start: number, length: number): string {
  let end = start;
  const limit = start + length;
  while (end < limit && bytes[end] !== 0) end++;
  return textDecoder.decode(bytes.subarray(start, end));
}

function readTarSize(header: Uint8Array): number {
  if ((header[124] & 0x80) !== 0) {
    let size = 0;
    for (let i = 125; i < 136; i++) size = size * 256 + header[i];
    return size;
  }
  const octal = readCString(header, 124, 12).trim();
  if (!octal) return 0;
  const parsed = Number.parseInt(octal, 8);
  if (!Number.isFinite(parsed) || parsed < 0) {
    throw new Error(`Invalid tar entry size: '${octal}'`);
  }
  return parsed;
}

function isZeroBlock(bytes: Uint8Array, offset: number): boolean {
  for (let i = 0; i < 512; i++) {
    if (bytes[offset + i] !== 0) return false;
  }
  return true;
}

function parsePaxPath(data: Uint8Array): string | null {
  const text = textDecoder.decode(data);
  for (const line of text.split("\n")) {
    const space = line.indexOf(" ");
    if (space === -1) continue;
    const kv = line.slice(space + 1);
    if (kv.startsWith("path=")) return kv.slice("path=".length);
  }
  return null;
}

async function gunzipBytes(compressed: Uint8Array): Promise<Uint8Array> {
  const stream = new Blob([compressed.slice()]).stream().pipeThrough(new DecompressionStream("gzip"));
  return new Uint8Array(await new Response(stream).arrayBuffer());
}

export async function readTarGzFiles(archiveBytes: Uint8Array): Promise<TarFileEntry[]> {
  const tar = await gunzipBytes(archiveBytes);
  const entries: TarFileEntry[] = [];
  let offset = 0;
  let pendingLongName: string | null = null;

  while (offset + 512 <= tar.length) {
    if (isZeroBlock(tar, offset)) break;
    const header = tar.subarray(offset, offset + 512);
    const size = readTarSize(header);
    const typeFlag = header[156];
    const dataStart = offset + 512;
    const dataEnd = dataStart + size;
    if (dataEnd > tar.length) {
      throw new Error(`Truncated tar archive at offset ${offset} (expected ${size} bytes)`);
    }

    const data = tar.subarray(dataStart, dataEnd);
    const nextOffset = dataStart + Math.ceil(size / 512) * 512;

    if (typeFlag === 0x4c) {
      pendingLongName = textDecoder.decode(data).replace(/\0+$/, "");
    } else if (typeFlag === 0x78) {
      const paxPath = parsePaxPath(data);
      if (paxPath) pendingLongName = paxPath;
    } else if (typeFlag === 0x00 || typeFlag === 0x30) {
      let name = pendingLongName;
      pendingLongName = null;
      if (!name) {
        const baseName = readCString(header, 0, 100);
        const prefix = readCString(header, 345, 155);
        name = prefix ? `${prefix}/${baseName}` : baseName;
      }
      entries.push({ name, data });
    } else {
      pendingLongName = null;
    }

    offset = nextOffset;
  }
  return entries;
}

function validateUnityPackagePathname(rawPathname: string, resolvedTargetDir: string): string {
  const firstLine = rawPathname.split(/\r?\n/)[0].trim();
  const normalized = firstLine.startsWith("./") ? firstLine.slice(2) : firstLine;
  if (
    !normalized ||
    normalized.includes("\0") ||
    normalized.includes("\\") ||
    normalized.startsWith("/") ||
    /^[A-Za-z]:/.test(normalized)
  ) {
    throw new Error(`Unsafe pathname in unitypackage (path traversal rejected): '${firstLine}'`);
  }
  const parts = normalized.split("/");
  if (parts.some((part) => part === "" || part === "." || part === "..")) {
    throw new Error(`Unsafe pathname in unitypackage (path traversal rejected): '${firstLine}'`);
  }
  const dest = resolve(resolvedTargetDir, normalized);
  const rel = relative(resolvedTargetDir, dest);
  if (!rel || rel.startsWith("..") || isAbsolute(rel)) {
    throw new Error(`Pathname escapes target directory: '${firstLine}'`);
  }
  return normalized;
}

export async function unpackUnityPackage(
  unitypackagePath: string,
  targetDir: string,
  includePrefix: string,
  dryRun: boolean,
): Promise<UnpackUnityPackageResult> {
  const archiveBytes = await Deno.readFile(unitypackagePath);
  const files = await readTarGzFiles(archiveBytes);
  const buckets = new Map<string, PackageAssetBucket>();

  for (const file of files) {
    const cleanName = file.name.replace(/^\.\//, "");
    const slash = cleanName.indexOf("/");
    if (slash === -1) continue;
    const key = cleanName.slice(0, slash);
    const leaf = cleanName.slice(slash + 1);
    let bucket = buckets.get(key);
    if (!bucket) {
      bucket = {};
      buckets.set(key, bucket);
    }
    if (leaf === "pathname") bucket.pathname = textDecoder.decode(file.data);
    else if (leaf === "asset") bucket.asset = file.data;
    else if (leaf === "asset.meta") bucket.meta = file.data;
  }

  const resolvedTarget = resolve(targetDir);
  const normalizedPrefix = includePrefix.replace(/\/+$/, "");
  const matchedDirs: Array<{ pathname: string; bucket: PackageAssetBucket }> = [];
  const matchedFiles: Array<{ pathname: string; bucket: PackageAssetBucket }> = [];

  for (const bucket of buckets.values()) {
    if (!bucket.pathname) continue;
    const pathname = validateUnityPackagePathname(bucket.pathname, resolvedTarget);
    if (pathname !== normalizedPrefix && !pathname.startsWith(`${normalizedPrefix}/`)) continue;
    if (bucket.asset !== undefined) matchedFiles.push({ pathname, bucket });
    else matchedDirs.push({ pathname, bucket });
  }

  let dirsCreated = 0;
  let filesWritten = 0;
  let metasWritten = 0;

  for (const { pathname, bucket } of matchedDirs) {
    const dest = resolve(resolvedTarget, pathname);
    if (!dryRun) {
      await ensureDir(dest);
      await ensureFolderMetaTree(resolvedTarget, dirname(dest), false);
      if (bucket.meta) await Deno.writeFile(`${dest}.meta`, bucket.meta);
    }
    dirsCreated++;
    if (bucket.meta) metasWritten++;
  }

  for (const { pathname, bucket } of matchedFiles) {
    const dest = resolve(resolvedTarget, pathname);
    if (!dryRun) {
      await ensureDir(dirname(dest));
      await ensureFolderMetaTree(resolvedTarget, dirname(dest), false);
      await Deno.writeFile(dest, bucket.asset!);
      if (bucket.meta) await Deno.writeFile(`${dest}.meta`, bucket.meta);
    }
    filesWritten++;
    if (bucket.meta) metasWritten++;
  }

  return { packageFile: unitypackagePath, includePrefix: normalizedPrefix, filesWritten, metasWritten, dirsCreated };
}

async function findMatchingUnityPackage(
  cacheDir: string,
  spec: UnpackPackageResourceSpec,
): Promise<string | null> {
  const pkgDirs: string[] = [];
  for await (const entry of Deno.readDir(cacheDir)) {
    if (entry.isDirectory && entry.name.startsWith(spec.packagePrefix)) {
      pkgDirs.push(join(cacheDir, entry.name));
    }
  }
  pkgDirs.sort((a, b) => a.localeCompare(b));
  const rx = globToRegExp(spec.unitypackageGlob, { extended: true, globstar: true });

  for (const pkgDir of pkgDirs) {
    const matches: string[] = [];
    for await (const entry of walk(pkgDir, { includeDirs: false })) {
      const rel = relative(pkgDir, entry.path).replaceAll("\\", "/");
      const base = rel.split("/").pop() ?? rel;
      if (rx.test(rel) || rx.test(base)) matches.push(entry.path);
    }
    if (matches.length > 0) {
      matches.sort((a, b) => a.localeCompare(b));
      return matches[0];
    }
  }
  return null;
}

export async function unpackConfiguredPackageResources(
  config: UnityBootstrapConfig,
  logger: Logger,
): Promise<UnpackUnityPackageResult[]> {
  if (config.unpackPackageResources.length === 0) return [];
  const cacheDir = join(config.targetDir, "Library", "PackageCache");
  if (!(await exists(cacheDir))) {
    if (config.dryRun) {
      logger.info(`Skipping package resource unpack in dry-run (absent ${cacheDir}).`);
      return [];
    }
    throw new Error(`PackageCache directory not found for unpackPackageResources: ${cacheDir}`);
  }

  const results: UnpackUnityPackageResult[] = [];
  for (const spec of config.unpackPackageResources) {
    const pkgFile = await findMatchingUnityPackage(cacheDir, spec);
    if (!pkgFile) {
      if (config.dryRun) {
        logger.info(`Skipping absent package resource in dry-run: ${spec.packagePrefix} (${spec.unitypackageGlob})`);
        continue;
      }
      throw new Error(
        `No unitypackage matching '${spec.unitypackageGlob}' under ${cacheDir}/${spec.packagePrefix}*`,
      );
    }
    const res = await unpackUnityPackage(pkgFile, config.targetDir, spec.includePrefix, config.dryRun);
    logger.info(
      `Unpacked '${spec.includePrefix}' from ${
        relative(cacheDir, pkgFile)
      }: files=${res.filesWritten}, metas=${res.metasWritten}, dirs=${res.dirsCreated}`,
    );
    results.push(res);
  }
  return results;
}
