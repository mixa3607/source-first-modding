import { join } from "@std/path";
import { z } from "zod";
import { loadRepoToolConfigWithRoot, type Override, scriptingBackendSchema } from "../lib/config.ts";
import {
  buildGameLayout,
  type GameLayout,
  hexraysHelpersSchema,
  optionalNonEmptyString,
  reconstructDatasetPathAnchors,
  reconstructDatasetsSchema,
  reconstructMcpConfigSchema,
  validateBackendDatasetConfig,
  validateCandidateDir,
} from "../lib/reconstruct/config.ts";
import type { HexRaysHelpers } from "../lib/reconstruct/hexrays.ts";
import { fullTypeName } from "../lib/reconstruct/types.ts";

const directory = import.meta.dirname!;

const taskSchema = z.strictObject({
  fullType: fullTypeName,
  directory: z.string().trim().min(1),
});

const schema = z.object({
  game: z.object({
    scriptingBackend: scriptingBackendSchema.default("il2cpp"),
    dataDir: optionalNonEmptyString,
  }).default({ scriptingBackend: "il2cpp" }),
  mcp: reconstructMcpConfigSchema,
  datasets: reconstructDatasetsSchema,
  mcpReconstruct: z.strictObject({
    assembly: z.string().trim().min(1).default("Assembly-CSharp"),
    sourceRoot: optionalNonEmptyString,
    workspaceRoot: optionalNonEmptyString,
    workRoot: optionalNonEmptyString,
    tasks: z.array(taskSchema).min(1).nullable().optional(),
    hexraysHelpers: hexraysHelpersSchema,
  }),
}).superRefine((cfg, ctx) => validateBackendDatasetConfig(cfg, ctx));

export interface McpReconstructConfig {
  scriptingBackend: GameLayout["scriptingBackend"];
  idaUrl: URL | null;
  assembly: string;
  workspaceRoot: string;
  workRoot: string;
  tasks: { fullType: string; directory: string; sourcePath: string }[];
  hexraysHelpers: HexRaysHelpers;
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

  const { game, mcp, datasets, mcpReconstruct } = loaded;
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
    dataDir: game.dataDir,
    assembly: mcpReconstruct.assembly,
    sourceRootOverride: mcpReconstruct.sourceRoot,
    datasets,
  });

  return {
    scriptingBackend: layout.scriptingBackend,
    idaUrl: mcp?.idaPro?.url ? new URL(mcp.idaPro.url) : null,
    assembly: mcpReconstruct.assembly,
    workspaceRoot,
    workRoot: mcpReconstruct.workRoot ?? join(repoRoot, "tools", "deno", "mcp-reconstruct"),
    tasks,
    hexraysHelpers: mcpReconstruct.hexraysHelpers as HexRaysHelpers,
    layout,
  };
}
