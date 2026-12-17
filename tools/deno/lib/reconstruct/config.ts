import { join, resolve } from "@std/path";
import { z } from "zod";
import { httpUrl, type ScriptingBackend } from "../config.ts";
import { assertFileWithin, isWithin } from "../paths.ts";
import { emptyHexRaysHelpers } from "./hexrays.ts";

export const optionalNonEmptyString = z.string().trim().min(1).nullable().optional();

const identifierSchema = z.string().trim().regex(
  /^[A-Za-z_][A-Za-z0-9_]*$/,
  "Expected a valid C identifier (for example sub_180001000)",
);
const hexAddressValueSchema = z.union([
  z.number().int().positive(),
  z.string().trim().regex(/^0x[0-9a-fA-F]{1,16}$/, "Expected a hex address like 0x182EB5D50"),
]).transform((value) => {
  const parsed = typeof value === "number" ? value : Number.parseInt(value, 16);
  if (!Number.isSafeInteger(parsed) || parsed <= 0) {
    throw new Error(`Invalid hexrays helper address: ${value}`);
  }
  return parsed;
});

export const hexraysHelpersSchema = z.strictObject({
  metadataInit: identifierSchema.nullable().default(null),
  nullReference: identifierSchema.nullable().default(null),
  indexOutOfRange: identifierSchema.nullable().default(null),
  gcWriteBarrierGlobals: z.array(hexAddressValueSchema).default([]),
}).default(() => ({ ...emptyHexRaysHelpers, gcWriteBarrierGlobals: [] }));

export const reconstructDatasetsSchema = z.object({
  gameAssembly: optionalNonEmptyString,
  idaDatabase: optionalNonEmptyString,
  il2cppDatabase: optionalNonEmptyString,
  cpp2ilOutput: optionalNonEmptyString,
  managedDir: optionalNonEmptyString,
  unityDatabase: optionalNonEmptyString,
  decompiledRoot: z.string().trim().min(1),
});

export const reconstructMcpConfigSchema = z.object({
  idaPro: z.object({
    url: httpUrl.nullable().optional(),
  }).optional(),
}).optional();

export function reconstructDatasetPathAnchors(root: string): Record<string, string> {
  return {
    "datasets.gameAssembly": root,
    "datasets.idaDatabase": root,
    "datasets.il2cppDatabase": root,
    "datasets.cpp2ilOutput": root,
    "datasets.managedDir": root,
    "datasets.unityDatabase": root,
    "datasets.decompiledRoot": root,
  };
}

export function validateBackendDatasetConfig(
  cfg: {
    game: { scriptingBackend: ScriptingBackend; dataDir?: string | null };
    mcp?: { idaPro?: { url?: string | null } };
    datasets: z.infer<typeof reconstructDatasetsSchema>;
  },
  ctx: z.RefinementCtx,
): void {
  if (cfg.game.scriptingBackend === "il2cpp") {
    if (!cfg.mcp?.idaPro?.url) {
      ctx.addIssue({
        code: "custom",
        path: ["mcp", "idaPro", "url"],
        message: "mcp.idaPro.url is required when game.scriptingBackend is 'il2cpp'",
      });
    }
    if (!cfg.datasets.gameAssembly) {
      ctx.addIssue({
        code: "custom",
        path: ["datasets", "gameAssembly"],
        message: "datasets.gameAssembly is required when game.scriptingBackend is 'il2cpp'",
      });
    }
    if (!cfg.datasets.idaDatabase) {
      ctx.addIssue({
        code: "custom",
        path: ["datasets", "idaDatabase"],
        message: "datasets.idaDatabase is required when game.scriptingBackend is 'il2cpp'",
      });
    }
    if (!cfg.datasets.il2cppDatabase) {
      ctx.addIssue({
        code: "custom",
        path: ["datasets", "il2cppDatabase"],
        message: "datasets.il2cppDatabase is required when game.scriptingBackend is 'il2cpp'",
      });
    }
  } else if (!cfg.datasets.managedDir && !cfg.game.dataDir) {
    ctx.addIssue({
      code: "custom",
      path: ["datasets", "managedDir"],
      message: "datasets.managedDir (or game.dataDir) is required when game.scriptingBackend is 'mono'",
    });
  }
}

export interface GameLayout {
  repoRoot: string;
  scriptingBackend: ScriptingBackend;
  gameAssembly: string | null;
  idaDatabase: string | null;
  il2cppDatabase: string | null;
  cpp2ilOutput?: string | null;
  managedDir: string | null;
  unityDatabase: string | null;
  decompiledRoot: string;
  sourceRoot: string;
}

export function buildGameLayout(options: {
  repoRoot: string;
  scriptingBackend: ScriptingBackend;
  dataDir?: string | null;
  assembly: string;
  sourceRootOverride?: string | null;
  datasets: z.infer<typeof reconstructDatasetsSchema>;
}): GameLayout {
  const { repoRoot, scriptingBackend, dataDir, assembly, sourceRootOverride, datasets } = options;
  const managedDir = datasets.managedDir ??
    (dataDir ? join(repoRoot, "original", "files", dataDir, "Managed") : null);
  const sourceRoot = sourceRootOverride ?? join(datasets.decompiledRoot, assembly);
  return {
    repoRoot,
    scriptingBackend,
    gameAssembly: datasets.gameAssembly ?? null,
    idaDatabase: datasets.idaDatabase ?? null,
    il2cppDatabase: datasets.il2cppDatabase ?? null,
    cpp2ilOutput: datasets.cpp2ilOutput ?? null,
    managedDir,
    unityDatabase: datasets.unityDatabase ?? null,
    decompiledRoot: datasets.decompiledRoot,
    sourceRoot,
  };
}

export async function validateCandidateDir(
  workspaceRoot: string,
  relativeDir: string,
  seenPaths: Set<string>,
): Promise<string> {
  const directory = resolve(workspaceRoot, relativeDir);
  if (!isWithin(workspaceRoot, directory) || await Deno.realPath(directory) !== directory) {
    throw new Error(`Candidate directory must be a real subdirectory of the workspace: ${relativeDir}`);
  }
  const sourcePath = await assertFileWithin(workspaceRoot, join(directory, "Candidate.cs"));
  if (seenPaths.has(sourcePath)) throw new Error(`Candidate is already registered: ${sourcePath}`);
  seenPaths.add(sourcePath);
  return sourcePath;
}
