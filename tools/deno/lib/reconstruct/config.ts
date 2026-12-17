import { join, resolve } from "@std/path";
import { z } from "zod";
import {
  httpUrl,
  loadRepoToolConfigWithRoot,
  type Override,
  type ScriptingBackend,
  scriptingBackendSchema,
} from "../config.ts";
import { assertFileWithin, isWithin } from "../paths.ts";
import { emptyHexRaysHelpers, type HexRaysHelpers } from "./hexrays.ts";
import { fullTypeName } from "./types.ts";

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
    "mcpReconstruct.sourceRoot": root,
  };
}

export function validateBackendDatasetConfig(
  cfg: {
    game: { scriptingBackend: ScriptingBackend; dataDir?: string | null };
    mcp?: { idaPro?: { url?: string | null } };
    datasets: z.infer<typeof reconstructDatasetsSchema>;
  },
  ctx: z.RefinementCtx,
  requireAllIl2CppDatasets: boolean,
): void {
  if (cfg.game.scriptingBackend === "il2cpp") {
    if (!cfg.mcp?.idaPro?.url) {
      ctx.addIssue({
        code: "custom",
        path: ["mcp", "idaPro", "url"],
        message: "mcp.idaPro.url is required when game.scriptingBackend is 'il2cpp'",
      });
    }
    if (requireAllIl2CppDatasets) {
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
    }
  } else if (requireAllIl2CppDatasets) {
    if (!cfg.datasets.managedDir && !cfg.game.dataDir) {
      ctx.addIssue({
        code: "custom",
        path: ["datasets", "managedDir"],
        message: "datasets.managedDir (or game.dataDir) is required when game.scriptingBackend is 'mono'",
      });
    }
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

const taskSchema = z.strictObject({
  fullType: fullTypeName,
  directory: z.string().trim().min(1),
});

const slottedTaskSchema = z.strictObject({
  fullType: fullTypeName,
  directory: z.string().trim().min(1).optional(),
});

const slotSchema = z.strictObject({
  directory: z.string().trim().min(1),
  mcpServerName: z.string().trim().min(1).optional(),
});

const preloadedInlineSchema = z.strictObject({
  idaUrl: httpUrl.nullable().optional(),
  assembly: z.string().trim().min(1).default("Assembly-CSharp"),
  sourceRoot: z.string().trim().min(1).optional(),
  managedDir: z.string().trim().min(1).nullable().optional(),
  workspaceRoot: z.string().trim().min(1),
  workRoot: z.string().trim().min(1).optional(),
  tasks: z.array(slottedTaskSchema).min(1),
  slots: z.array(slotSchema).min(1).optional(),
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
}).superRefine((cfg, ctx) => validateBackendDatasetConfig(cfg, ctx, true));

export interface BatchConfigInput {
  idaUrl?: string | null;
  assembly?: string;
  sourceRoot?: string;
  managedDir?: string | null;
  workspaceRoot: string;
  workRoot?: string;
  tasks: { fullType: string; directory?: string }[];
  slots?: { directory: string; mcpServerName?: string }[];
}

export interface LoadedReconstructionContext {
  hexraysHelpers: HexRaysHelpers;
  layout: GameLayout;
}

export interface ReadBatchConfigOptions {
  profiles?: string[];
  overrides?: Override[];
  inline?: BatchConfigInput;
  preloaded?: LoadedReconstructionContext;
}

const inlineKeyMap: Partial<Record<keyof BatchConfigInput, string>> = {
  idaUrl: "mcp.idaPro.url",
  assembly: "mcpReconstruct.assembly",
  sourceRoot: "mcpReconstruct.sourceRoot",
  managedDir: "datasets.managedDir",
  workspaceRoot: "mcpReconstruct.workspaceRoot",
  workRoot: "mcpReconstruct.workRoot",
  tasks: "mcpReconstruct.tasks",
};

async function loadConfig(options: ReadBatchConfigOptions = {}) {
  if (options.preloaded && options.inline) {
    if (options.profiles?.length || options.overrides?.length) {
      throw new Error("Preloaded batch configuration cannot be combined with profiles or overrides");
    }
    const parsed = preloadedInlineSchema.parse(options.inline);
    const sourceRoot = parsed.sourceRoot ?? options.preloaded.layout.sourceRoot;
    const managedDir = parsed.managedDir ?? options.preloaded.layout.managedDir;
    return {
      config: {
        idaUrl: parsed.idaUrl ?? null,
        assembly: parsed.assembly,
        workspaceRoot: parsed.workspaceRoot,
        workRoot: parsed.workRoot,
        tasks: parsed.tasks,
        slots: parsed.slots,
        hexraysHelpers: options.preloaded.hexraysHelpers,
      },
      layout: {
        ...options.preloaded.layout,
        managedDir,
        sourceRoot,
      },
    };
  }

  const overrides: Override[] = [];
  if (options.inline) {
    for (const [key, value] of Object.entries(options.inline)) {
      if (value === undefined) continue;
      const mapped = inlineKeyMap[key as keyof BatchConfigInput];
      if (mapped) overrides.push([mapped, value]);
    }
  }
  if (options.overrides) overrides.push(...options.overrides);

  const { repoRoot, config: loaded } = await loadRepoToolConfigWithRoot({
    tool: "mcp-reconstruct",
    startDirectory: import.meta.dirname!,
    profiles: options.profiles,
    overrides: overrides.length > 0 ? overrides : undefined,
    schema,
    pathAnchors: (root) => ({
      ...reconstructDatasetPathAnchors(root),
      "mcpReconstruct.workRoot": root,
      "mcpReconstruct.workspaceRoot": root,
    }),
  });

  const { game, mcp, datasets, mcpReconstruct } = loaded;
  const layout = buildGameLayout({
    repoRoot,
    scriptingBackend: game.scriptingBackend,
    dataDir: game.dataDir,
    assembly: mcpReconstruct.assembly,
    sourceRootOverride: mcpReconstruct.sourceRoot,
    datasets,
  });

  return {
    config: {
      idaUrl: mcp?.idaPro?.url ?? null,
      assembly: mcpReconstruct.assembly,
      workspaceRoot: mcpReconstruct.workspaceRoot ?? null,
      workRoot: mcpReconstruct.workRoot ?? null,
      tasks: mcpReconstruct.tasks ?? null,
      slots: undefined as { directory: string; mcpServerName?: string }[] | undefined,
      hexraysHelpers: mcpReconstruct.hexraysHelpers as HexRaysHelpers,
    },
    layout,
  };
}

export async function readBatchConfig(options: ReadBatchConfigOptions = {}) {
  const { config, layout } = await loadConfig(options);
  if (!config.workspaceRoot || !config.tasks) {
    throw new Error("Batch configuration requires workspaceRoot and tasks");
  }
  const workspaceRoot = await Deno.realPath(config.workspaceRoot);

  const validateCandidateDir = async (
    relativeDir: string,
    seenPaths: Set<string>,
  ): Promise<string> => {
    const directory = resolve(workspaceRoot, relativeDir);
    if (!isWithin(workspaceRoot, directory) || await Deno.realPath(directory) !== directory) {
      throw new Error(`Candidate directory must be a real subdirectory of the workspace: ${relativeDir}`);
    }
    const sourcePath = await assertFileWithin(workspaceRoot, join(directory, "Candidate.cs"));
    if (seenPaths.has(sourcePath)) throw new Error(`Candidate is already registered: ${sourcePath}`);
    seenPaths.add(sourcePath);
    return sourcePath;
  };

  let slots: { directory: string; mcpServerName?: string; sourcePath: string }[] | undefined;
  let tasks: { fullType: string; directory: string; sourcePath: string }[];
  if (config.slots && config.slots.length > 0) {
    const slotPaths = new Set<string>();
    slots = [];
    for (const slot of config.slots) {
      const sourcePath = await validateCandidateDir(slot.directory, slotPaths);
      slots.push({ ...slot, sourcePath });
    }
    tasks = config.tasks.map((task) => ({
      fullType: task.fullType,
      directory: task.directory ?? "",
      sourcePath: "",
    }));
  } else {
    const paths = new Set<string>();
    tasks = [];
    for (const task of config.tasks) {
      if (!task.directory) {
        throw new Error(`Task '${task.fullType}' requires a directory when slots are not configured`);
      }
      const sourcePath = await validateCandidateDir(task.directory, paths);
      tasks.push({ fullType: task.fullType, directory: task.directory, sourcePath });
    }
  }

  return {
    scriptingBackend: layout.scriptingBackend,
    idaUrl: config.idaUrl ? new URL(config.idaUrl) : null,
    assembly: config.assembly,
    workspaceRoot,
    workRoot: config.workRoot ?? join(layout.repoRoot, "tools", "deno", "mcp-reconstruct"),
    tasks,
    slots,
    hexraysHelpers: config.hexraysHelpers,
    layout,
  };
}
