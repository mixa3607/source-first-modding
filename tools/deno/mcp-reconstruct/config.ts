import { join, resolve } from "@std/path";
import { z } from "zod";
import { defaultSfmToolsDll, httpUrl, loadRepoToolConfigWithRoot, type Override } from "../lib/config.ts";
import { assertFileExists, assertFileWithin, isWithin } from "../lib/paths.ts";
import { emptyHexRaysHelpers, type HexRaysHelpers } from "./hexrays.ts";
import { fullTypeName } from "../lib/reconstruction.ts";

const componentDirectory = import.meta.dirname!;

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
const hexraysHelpersSchema = z.strictObject({
  metadataInit: identifierSchema.nullable().default(null),
  nullReference: identifierSchema.nullable().default(null),
  indexOutOfRange: identifierSchema.nullable().default(null),
  gcWriteBarrierGlobals: z.array(hexAddressValueSchema).default([]),
}).default(() => ({ ...emptyHexRaysHelpers, gcWriteBarrierGlobals: [] }));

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
  idaUrl: httpUrl,
  assembly: z.string().trim().min(1).default("Assembly-CSharp"),
  sourceRoot: z.string().trim().min(1).optional(),
  checkerDll: z.string().trim().min(1).optional(),
  workspaceRoot: z.string().trim().min(1),
  workRoot: z.string().trim().min(1).optional(),
  tasks: z.array(slottedTaskSchema).min(1),
  slots: z.array(slotSchema).min(1).optional(),
});

const schema = z.object({
  mcp: z.object({
    idaPro: z.strictObject({
      url: httpUrl,
    }),
  }),
  datasets: z.object({
    gameAssembly: z.string().trim().min(1),
    idaDatabase: z.string().trim().min(1),
    il2cppDatabase: z.string().trim().min(1),
    unityDatabase: z.string().trim().min(1),
    decompiledRoot: z.string().trim().min(1),
  }),
  mcpReconstruct: z.strictObject({
    assembly: z.string().trim().min(1).default("Assembly-CSharp"),
    checkerDll: z.string().trim().min(1).nullable().optional(),
    sourceRoot: z.string().trim().min(1).nullable().optional(),
    workspaceRoot: z.string().trim().min(1).nullable().optional(),
    workRoot: z.string().trim().min(1).nullable().optional(),
    tasks: z.array(taskSchema).min(1).nullable().optional(),
    hexraysHelpers: hexraysHelpersSchema,
  }),
});

export interface BatchConfigInput {
  idaUrl?: string;
  assembly?: string;
  sourceRoot?: string;
  checkerDll?: string;
  workspaceRoot: string;
  workRoot?: string;
  tasks: { fullType: string; directory?: string }[];
  slots?: { directory: string; mcpServerName?: string }[];
}

export interface GameLayout {
  componentDirectory: string;
  repoRoot: string;
  gameAssembly: string;
  idaDatabase: string;
  il2cppDatabase: string;
  unityDatabase: string;
  decompiledRoot: string;
  sourceRoot: string;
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
  checkerDll: "mcpReconstruct.checkerDll",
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
    const checkerDll = parsed.checkerDll ?? defaultSfmToolsDll(options.preloaded.layout.repoRoot);
    return {
      config: {
        idaUrl: parsed.idaUrl,
        assembly: parsed.assembly,
        checkerDll,
        workspaceRoot: parsed.workspaceRoot,
        workRoot: parsed.workRoot,
        tasks: parsed.tasks,
        slots: parsed.slots,
        hexraysHelpers: options.preloaded.hexraysHelpers,
      },
      layout: {
        ...options.preloaded.layout,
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
    startDirectory: componentDirectory,
    profiles: options.profiles,
    overrides: overrides.length > 0 ? overrides : undefined,
    schema,
    pathAnchors: (root) => ({
      "datasets.gameAssembly": root,
      "datasets.idaDatabase": root,
      "datasets.il2cppDatabase": root,
      "datasets.unityDatabase": root,
      "datasets.decompiledRoot": root,
      "mcpReconstruct.checkerDll": root,
      "mcpReconstruct.sourceRoot": root,
      "mcpReconstruct.workRoot": root,
      "mcpReconstruct.workspaceRoot": root,
    }),
  });

  const { mcp, datasets, mcpReconstruct } = loaded;
  const sourceRoot = mcpReconstruct.sourceRoot ?? join(datasets.decompiledRoot, mcpReconstruct.assembly);
  const checkerDll = mcpReconstruct.checkerDll ?? defaultSfmToolsDll(repoRoot);

  return {
    config: {
      idaUrl: mcp.idaPro.url,
      assembly: mcpReconstruct.assembly,
      checkerDll,
      workspaceRoot: mcpReconstruct.workspaceRoot,
      workRoot: mcpReconstruct.workRoot,
      tasks: mcpReconstruct.tasks,
      slots: undefined as { directory: string; mcpServerName?: string }[] | undefined,
      hexraysHelpers: mcpReconstruct.hexraysHelpers as HexRaysHelpers,
    },
    layout: {
      componentDirectory,
      repoRoot,
      gameAssembly: datasets.gameAssembly,
      idaDatabase: datasets.idaDatabase,
      il2cppDatabase: datasets.il2cppDatabase,
      unityDatabase: datasets.unityDatabase,
      decompiledRoot: datasets.decompiledRoot,
      sourceRoot,
    },
  };
}

export async function readBatchConfig(options: ReadBatchConfigOptions = {}) {
  const { config, layout } = await loadConfig(options);
  if (!config.workspaceRoot || !config.tasks) {
    throw new Error("Batch configuration requires workspaceRoot and tasks");
  }
  await assertFileExists(config.checkerDll);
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
    idaUrl: new URL(config.idaUrl),
    assembly: config.assembly,
    checkerDll: config.checkerDll,
    workspaceRoot,
    workRoot: config.workRoot ?? componentDirectory,
    tasks,
    slots,
    hexraysHelpers: config.hexraysHelpers,
    layout,
  };
}

export async function readGameLayout(
  options: { profiles?: string[]; overrides?: Override[] } = {},
): Promise<GameLayout & { hexraysHelpers: HexRaysHelpers }> {
  const { config, layout } = await loadConfig(options);
  return {
    ...layout,
    sourceRoot: await Deno.realPath(layout.sourceRoot),
    hexraysHelpers: config.hexraysHelpers,
  };
}
