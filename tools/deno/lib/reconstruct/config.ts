import { dirname, join, resolve } from "@std/path";
import { z } from "zod";
import type { ScriptingBackend } from "../config.ts";
import { assertFileWithin, isWithin } from "../paths.ts";

export const optionalNonEmptyString = z.string().trim().min(1).nullable().optional();

export const kunaLangSchema = z.enum(["c", "csharp"]);
export type KunaLang = z.infer<typeof kunaLangSchema>;

export const kunaConfigSchema = z.strictObject({
  binary: optionalNonEmptyString,
  il2cppDir: optionalNonEmptyString,
  ssa: z.boolean(),
  lang: kunaLangSchema,
});

export interface ResolvedKunaConfig {
  binary: string;
  il2cppDir: string;
  ssa: boolean;
  lang: KunaLang;
}

export const reconstructDatasetsSchema = z.object({
  gameAssembly: optionalNonEmptyString,
  il2cppDatabase: optionalNonEmptyString,
  cpp2ilOutput: optionalNonEmptyString,
  managedDir: optionalNonEmptyString,
  unityDatabase: optionalNonEmptyString,
  decompiledRoot: z.string().trim().min(1),
  reconstructedRoot: optionalNonEmptyString,
});

export function reconstructDatasetPathAnchors(root: string): Record<string, string> {
  return {
    "datasets.gameAssembly": root,
    "datasets.il2cppDatabase": root,
    "datasets.cpp2ilOutput": root,
    "datasets.managedDir": root,
    "datasets.unityDatabase": root,
    "datasets.decompiledRoot": root,
    "datasets.reconstructedRoot": root,
    "kuna.binary": root,
    "kuna.il2cppDir": root,
  };
}

export function validateBackendDatasetConfig(
  cfg: {
    game: { scriptingBackend: ScriptingBackend };
    datasets: z.infer<typeof reconstructDatasetsSchema>;
    kuna?: z.infer<typeof kunaConfigSchema>;
  },
  ctx: z.RefinementCtx,
): void {
  if (cfg.game.scriptingBackend === "il2cpp") {
    if (!cfg.datasets.gameAssembly) {
      ctx.addIssue({
        code: "custom",
        path: ["datasets", "gameAssembly"],
        message: "datasets.gameAssembly is required when game.scriptingBackend is 'il2cpp'",
      });
    }
    if (!cfg.datasets.il2cppDatabase) {
      ctx.addIssue({
        code: "custom",
        path: ["datasets", "il2cppDatabase"],
        message: "datasets.il2cppDatabase is required when game.scriptingBackend is 'il2cpp'",
      });
    }
    if (!cfg.kuna?.binary) {
      ctx.addIssue({
        code: "custom",
        path: ["kuna", "binary"],
        message: "kuna.binary is required when game.scriptingBackend is 'il2cpp'",
      });
    }
  } else if (!cfg.datasets.managedDir) {
    ctx.addIssue({
      code: "custom",
      path: ["datasets", "managedDir"],
      message: "datasets.managedDir is required when game.scriptingBackend is 'mono'",
    });
  }
}

export interface GameLayout {
  repoRoot: string;
  scriptingBackend: ScriptingBackend;
  gameAssembly: string | null;
  il2cppDatabase: string | null;
  cpp2ilOutput: string | null;
  managedDir: string | null;
  unityDatabase: string | null;
  decompiledRoot: string;
  reconstructedRoot?: string | null;
  sourceRoot: string;
  kuna: ResolvedKunaConfig | null;
}

export function buildGameLayout(options: {
  repoRoot: string;
  scriptingBackend: ScriptingBackend;
  assembly: string;
  sourceRootOverride?: string | null;
  datasets: z.infer<typeof reconstructDatasetsSchema>;
  kuna?: z.infer<typeof kunaConfigSchema>;
}): GameLayout {
  const { repoRoot, scriptingBackend, assembly, sourceRootOverride, datasets, kuna } = options;
  const sourceRoot = sourceRootOverride ?? join(datasets.decompiledRoot, assembly);
  const resolvedKuna: ResolvedKunaConfig | null = scriptingBackend === "il2cpp" && kuna?.binary &&
      (kuna.il2cppDir || datasets.il2cppDatabase)
    ? {
      binary: kuna.binary,
      il2cppDir: kuna.il2cppDir ?? dirname(datasets.il2cppDatabase!),
      ssa: kuna.ssa,
      lang: kuna.lang,
    }
    : null;
  return {
    repoRoot,
    scriptingBackend,
    gameAssembly: datasets.gameAssembly ?? null,
    il2cppDatabase: datasets.il2cppDatabase ?? null,
    cpp2ilOutput: datasets.cpp2ilOutput ?? null,
    managedDir: datasets.managedDir ?? null,
    unityDatabase: datasets.unityDatabase ?? null,
    decompiledRoot: datasets.decompiledRoot,
    reconstructedRoot: datasets.reconstructedRoot ?? null,
    sourceRoot,
    kuna: resolvedKuna,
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
