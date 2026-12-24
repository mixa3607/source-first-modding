import { z } from "zod";
import { loadRepoToolConfigWithRoot, type Override, scriptingBackendSchema } from "../lib/config.ts";
import {
  buildGameLayout,
  type GameLayout,
  kunaConfigSchema,
  optionalNonEmptyString,
  reconstructDatasetPathAnchors,
  reconstructDatasetsSchema,
  validateBackendDatasetConfig,
  validateCandidateDir,
} from "../lib/reconstruct/config.ts";
import { fullTypeName } from "../lib/reconstruct/types.ts";

const directory = import.meta.dirname!;

const taskSchema = z.strictObject({
  fullType: fullTypeName,
  directory: z.string().trim().min(1),
});

const schema = z.object({
  game: z.object({
    scriptingBackend: scriptingBackendSchema,
  }),
  datasets: reconstructDatasetsSchema,
  kuna: kunaConfigSchema,
  mcpReconstruct: z.strictObject({
    assembly: z.string().trim().min(1),
    sourceRoot: optionalNonEmptyString,
    workspaceRoot: optionalNonEmptyString,
    workRoot: z.string().trim().min(1),
    tasks: z.array(taskSchema).min(1).nullable().optional(),
  }),
}).superRefine((cfg, ctx) => validateBackendDatasetConfig(cfg, ctx));

export interface McpReconstructConfig {
  scriptingBackend: GameLayout["scriptingBackend"];
  assembly: string;
  workspaceRoot: string;
  workRoot: string;
  tasks: { fullType: string; directory: string; sourcePath: string }[];
  layout: GameLayout;
}

export async function loadConfig(
  profiles: string[] = [],
  overrides: Override[] = [],
): Promise<McpReconstructConfig> {
  const { repoRoot, config: loaded } = await loadRepoToolConfigWithRoot({
    tool: "mcp-reconstruct",
    startDirectory: directory,
    profiles,
    overrides,
    schema,
    pathAnchors: (root) => ({
      ...reconstructDatasetPathAnchors(root),
      "mcpReconstruct.sourceRoot": root,
      "mcpReconstruct.workRoot": root,
      "mcpReconstruct.workspaceRoot": root,
    }),
  });

  const { game, datasets, kuna, mcpReconstruct } = loaded;
  if (!mcpReconstruct.workspaceRoot || !mcpReconstruct.tasks) {
    throw new Error("Batch configuration requires mcpReconstruct.workspaceRoot and mcpReconstruct.tasks");
  }

  const workspaceRoot = await Deno.realPath(mcpReconstruct.workspaceRoot);
  const seenPaths = new Set<string>();
  const tasks: { fullType: string; directory: string; sourcePath: string }[] = [];
  for (const task of mcpReconstruct.tasks) {
    const sourcePath = await validateCandidateDir(workspaceRoot, task.directory, seenPaths);
    tasks.push({ fullType: task.fullType, directory: task.directory, sourcePath });
  }

  const layout = buildGameLayout({
    repoRoot,
    scriptingBackend: game.scriptingBackend,
    assembly: mcpReconstruct.assembly,
    sourceRootOverride: mcpReconstruct.sourceRoot,
    datasets,
    kuna,
  });

  return {
    scriptingBackend: layout.scriptingBackend,
    assembly: mcpReconstruct.assembly,
    workspaceRoot,
    workRoot: mcpReconstruct.workRoot,
    tasks,
    layout,
  };
}
