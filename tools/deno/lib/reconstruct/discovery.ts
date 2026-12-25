import { join, relative } from "@std/path";
import { DatabaseSync } from "node:sqlite";
import { z } from "zod";
import { removeIfExists, toPosix } from "../paths.ts";
import { runSfmToolsJson } from "../sfm_tools.ts";
import type { ReconstructLogger } from "./backend.ts";
import type { GameLayout } from "./config.ts";
import { createCSharpReference } from "./csharp.ts";
import { qualify } from "./metadata_index.ts";
import { isValidFullType, parseFullType, splitTypeCandidates, stripGenericArguments } from "./types.ts";

export const SKIPPED_DISCOVERY_DIRS = new Set(["Properties", "obj", "bin", "Cpp2ILInjected"]);
export const SKIPPED_GENERATED_FILES = new Set([
  "AssemblyInfo.cs",
  "UnitySourceGeneratedAssemblyMonoScriptTypes_v1.cs",
  "SfmReconstructionAttribute.cs",
]);
const skippedDiscoveryTypeNames = new Set([
  "UnitySourceGeneratedAssemblyMonoScriptTypes_v1",
  "SfmReconstructionAttribute",
  "Sfm.ReconstructionAttribute",
]);
const skippedDiscoveryNamespaces = new Set(["Cpp2ILInjected"]);
const skippedDiscoveryKinds = new Set(["enum", "interface", "delegate"]);
const monoDiscoveryIndexTimeout = 120_000;

const monoDiscoveryIndexSummarySchema = z.object({
  outputPath: z.string(),
  assembliesIndexed: z.number(),
  typesIndexed: z.number(),
  fieldsIndexed: z.number(),
  methodsIndexed: z.number(),
  stringsIndexed: z.number(),
});

interface DiscoveredMetadataTypeRow {
  id: number;
  namespace: string;
  name: string;
  kind: string;
}

export interface ResolvedTypeSource {
  fullType: string;
  namespace: string;
  name: string;
  sourcePath: string;
  sourceRelative: string;
  sourceBytes: number;
}

function isSkippedSourceRelativePath(relPosix: string): boolean {
  const segments = relPosix.split("/");
  if (segments.some((segment) => segment.startsWith("."))) return true;
  if (segments.slice(0, -1).some((segment) => SKIPPED_DISCOVERY_DIRS.has(segment))) return true;
  const fileName = segments[segments.length - 1];
  return SKIPPED_GENERATED_FILES.has(fileName);
}

function isSkippedDiscoveryType(namespace: string, name: string, kind: string): boolean {
  if (skippedDiscoveryKinds.has(kind)) return true;
  const fullType = qualify({ namespace, name });
  if (!isValidFullType(fullType)) return true;
  if (skippedDiscoveryTypeNames.has(fullType) || skippedDiscoveryTypeNames.has(name)) return true;
  if (
    namespace.length > 0 &&
    [...skippedDiscoveryNamespaces].some((ns) => namespace === ns || namespace.startsWith(`${ns}.`))
  ) {
    return true;
  }
  return false;
}

async function discoverTypesFromMetadataDatabase(options: {
  databasePath: string;
  assembly: string;
  sourceRoot: string;
  requireNativeMethodVa: boolean;
}): Promise<string[]> {
  const resolvedSourceRoot = await Deno.realPath(options.sourceRoot);
  const csharp = createCSharpReference(resolvedSourceRoot);
  const assemblyImage = `${options.assembly}.dll`;

  using db = new DatabaseSync(options.databasePath, { readOnly: true });
  const topLevelTypes = db
    .prepare("SELECT id, namespace, name, kind FROM types WHERE image = ? AND enclosing_type_id IS NULL")
    .all(assemblyImage) as unknown as DiscoveredMetadataTypeRow[];
  const methodFilter = options.requireNativeMethodVa ? " WHERE m.va_hex IS NOT NULL" : "";
  const typesWithMethods = new Set(
    (db
      .prepare(
        `WITH RECURSIVE ancestry(id, root_id) AS (
           SELECT id, id FROM types WHERE image = ? AND enclosing_type_id IS NULL
           UNION ALL
           SELECT t.id, a.root_id FROM types t JOIN ancestry a ON t.enclosing_type_id = a.id
         )
         SELECT DISTINCT a.root_id
         FROM ancestry a
         JOIN methods m ON m.type_id = a.id${methodFilter}`,
      )
      .all(assemblyImage) as unknown as { root_id: number }[]).map((row) => row.root_id),
  );
  const selectGenericInstantiation = options.requireNativeMethodVa
    ? db.prepare(
      `SELECT 1 FROM script_methods
       WHERE va_hex IS NOT NULL
         AND (instr(name, ?) = 1 OR instr(name, ?) = 1 OR instr(name, ?) = 1)
       LIMIT 1`,
    )
    : null;

  const discovered = new Set<string>();
  for (const row of topLevelTypes) {
    if (isSkippedDiscoveryType(row.namespace, row.name, row.kind)) continue;
    const fullType = qualify(row);
    let hasMethod = typesWithMethods.has(row.id);
    if (!hasMethod && selectGenericInstantiation && row.name.includes("<")) {
      const stripped = stripGenericArguments(fullType);
      hasMethod = selectGenericInstantiation.get(`${stripped}<`, `${stripped}.`, `${stripped}$$`) !== undefined;
    }
    if (!hasMethod) continue;

    const sourcePath = await csharp.findTypeSource(row.namespace, row.name);
    if (!sourcePath) continue;
    if (isSkippedSourceRelativePath(toPosix(relative(resolvedSourceRoot, sourcePath)))) continue;
    discovered.add(fullType);
  }
  return [...discovered].sort((a, b) => a.localeCompare(b));
}

export function discoverTypesFromIl2CppDatabase(
  il2cppDatabase: string,
  assembly: string,
  sourceRoot: string,
): Promise<string[]> {
  return discoverTypesFromMetadataDatabase({
    databasePath: il2cppDatabase,
    assembly,
    sourceRoot,
    requireNativeMethodVa: true,
  });
}

export function discoverTypesFromMonoDatabase(
  monoDatabase: string,
  assembly: string,
  sourceRoot: string,
): Promise<string[]> {
  return discoverTypesFromMetadataDatabase({
    databasePath: monoDatabase,
    assembly,
    sourceRoot,
    requireNativeMethodVa: false,
  });
}

export async function discoverReconstructTypes(options: {
  layout: GameLayout;
  assembly: string;
  tempRoot?: string;
  logger?: ReconstructLogger;
}): Promise<string[]> {
  const { layout, assembly, logger } = options;
  if (layout.scriptingBackend === "il2cpp") {
    if (!layout.il2cppDatabase) {
      throw new Error("IL2CPP type discovery requires datasets.il2cppDatabase");
    }
    return await discoverTypesFromIl2CppDatabase(layout.il2cppDatabase, assembly, layout.sourceRoot);
  }

  if (!layout.managedDir) {
    throw new Error("Mono type discovery requires datasets.managedDir");
  }
  const managedDir = await Deno.realPath(layout.managedDir);
  if (options.tempRoot) {
    await Deno.mkdir(options.tempRoot, { recursive: true });
  }
  const tempDir = await Deno.makeTempDir({
    ...(options.tempRoot ? { dir: options.tempRoot } : {}),
    prefix: "class-reconstruct-discover-",
  });
  try {
    const indexPath = join(tempDir, "mono-index.sqlite");
    logger?.info(`Indexing Mono metadata for type discovery from ${managedDir} (${assembly}.dll)...`);
    await runSfmToolsJson({
      repoRoot: layout.repoRoot,
      args: [
        "reconstruct",
        "mono-index",
        "--managed-dir",
        managedDir,
        "--assembly",
        assembly,
        "--output",
        indexPath,
      ],
      schema: monoDiscoveryIndexSummarySchema,
      cwd: layout.repoRoot,
      timeoutMs: monoDiscoveryIndexTimeout,
      label: "Mono metadata index build for discovery",
    });
    return await discoverTypesFromMonoDatabase(indexPath, assembly, layout.sourceRoot);
  } finally {
    await removeIfExists(tempDir, { recursive: true });
  }
}

export async function resolveTypeSources(
  layout: {
    repoRoot: string;
    sourceRoot: string;
  },
  types: readonly string[],
): Promise<ResolvedTypeSource[]> {
  const csharp = createCSharpReference(layout.sourceRoot);
  const resolved: ResolvedTypeSource[] = [];
  for (const fullType of types) {
    parseFullType(fullType);
    let matchedNs = "";
    let matchedName = fullType;
    let sourcePath: string | null = null;
    for (const { namespace, name } of splitTypeCandidates(fullType)) {
      const candidate = await csharp.findTypeSource(namespace, name);
      if (candidate) {
        matchedNs = namespace;
        matchedName = name;
        sourcePath = candidate;
        break;
      }
    }
    if (!sourcePath) {
      throw new Error(`No decompiled source for '${fullType}' under ${layout.sourceRoot}`);
    }
    const sourceBytes = (await Deno.stat(sourcePath)).size;
    resolved.push({
      fullType,
      namespace: matchedNs,
      name: matchedName,
      sourcePath,
      sourceRelative: relative(layout.repoRoot, sourcePath),
      sourceBytes,
    });
  }
  return resolved;
}
