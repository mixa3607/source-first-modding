import { join } from "@std/path";
import { z } from "zod";
import {
  defaultSfmToolsDll,
  type GameIdentity,
  gameIdentitySchema,
  httpUrl,
  loadRepoToolConfigWithRoot,
  type Override,
  type ScriptingBackend,
} from "../lib/config.ts";
import { openCodeSectionSchema, type ProvidersMap } from "../lib/opencode.ts";
import { fullTypeName } from "../lib/reconstruction.ts";
import { type GameLayout, hexraysHelpersSchema, mcpReconstructDirectory } from "../mcp-reconstruct/config.ts";
import { emptyHexRaysHelpers, type HexRaysHelpers } from "../mcp-reconstruct/hexrays.ts";

const directory = import.meta.dirname!;

export const stepBudgetSchema = z.strictObject({
  base: z.number().min(0).max(1000).default(18),
  perKb: z.number().min(0).max(100).default(0.8),
  min: z.number().int().min(1).max(1000).default(20),
  max: z.number().int().min(1).max(1000).default(60),
}).refine((budget) => budget.min <= budget.max, {
  message: "stepBudget.min must be <= stepBudget.max",
  path: ["min"],
});

export type StepBudgetConfig = z.infer<typeof stepBudgetSchema>;

export const defaultStepBudget: StepBudgetConfig = {
  base: 18,
  perKb: 0.8,
  min: 20,
  max: 60,
};

export function resolveTaskSteps(
  sourceBytes: number,
  fixedSteps: number | null,
  budget: StepBudgetConfig = defaultStepBudget,
): number {
  if (fixedSteps !== null) return fixedSteps;
  const computed = Math.ceil(budget.base + (Math.max(0, sourceBytes) / 1024) * budget.perKb);
  return Math.min(budget.max, Math.max(budget.min, computed));
}

export function defaultAgentDir(repoRoot: string, backend: ScriptingBackend): string {
  const name = backend === "mono" ? "reconstruct-mono" : "reconstruct";
  return join(repoRoot, "tools", "deno", "class-reconstruct", "agents", name);
}

const sectionSchema = z.strictObject({
  model: z.string().trim().min(1),
  assembly: z.string().trim().min(1).default("Assembly-CSharp"),
  concurrency: z.number().int().min(1).max(64),
  steps: z.number().int().min(1).max(1000).nullable().default(null),
  stepBudget: stepBudgetSchema.default(defaultStepBudget),
  maxStalledChecks: z.number().int().min(0).max(100).default(6),
  timeoutMinutes: z.number().int().min(1).max(1440),
  checkerDll: z.string().trim().min(1).nullable().optional(),
  output: z.string().trim().min(1),
  agentDir: z.string().trim().min(1).nullable().optional(),
  types: z.array(fullTypeName).min(1),
}).refine((config) => new Set(config.types).size === config.types.length, {
  message: "types must be unique",
  path: ["types"],
});

const optionalNonEmptyString = z.string().trim().min(1).nullable().optional();

const schema = z.object({
  game: gameIdentitySchema.extend({
    dataDir: optionalNonEmptyString,
  }),
  mcp: z.object({
    idaPro: z.object({
      url: httpUrl.nullable().optional(),
    }).optional(),
  }).optional(),
  datasets: z.object({
    gameAssembly: optionalNonEmptyString,
    idaDatabase: optionalNonEmptyString,
    il2cppDatabase: optionalNonEmptyString,
    cpp2ilOutput: optionalNonEmptyString,
    managedDir: optionalNonEmptyString,
    unityDatabase: optionalNonEmptyString,
    decompiledRoot: z.string().trim().min(1),
  }),
  mcpReconstruct: z.object({
    sourceRoot: optionalNonEmptyString,
    hexraysHelpers: hexraysHelpersSchema,
  }).optional(),
  opencode: openCodeSectionSchema,
  classReconstruct: sectionSchema,
}).superRefine((cfg, ctx) => {
  if (cfg.game.scriptingBackend === "il2cpp" && !cfg.mcp?.idaPro?.url) {
    ctx.addIssue({
      code: "custom",
      path: ["mcp", "idaPro", "url"],
      message: "mcp.idaPro.url is required when game.scriptingBackend is 'il2cpp'",
    });
  }
});

export interface ClassReconstructConfig {
  game: GameIdentity;
  model: string;
  assembly: string;
  concurrency: number;
  steps: number | null;
  stepBudget: StepBudgetConfig;
  maxStalledChecks: number;
  timeoutMinutes: number;
  idaUrl: string | null;
  decompiledRoot: string;
  managedDir: string | null;
  checkerDll: string;
  output: string;
  agentDir: string;
  opencode: string;
  tempRoot: string;
  env: Record<string, string>;
  providers: ProvidersMap;
  types: string[];
  layout: GameLayout;
  hexraysHelpers: HexRaysHelpers;
}

export async function loadConfig(
  profiles: string[] = [],
  overrides: Override[] = [],
): Promise<ClassReconstructConfig> {
  const { repoRoot, config: loaded } = await loadRepoToolConfigWithRoot({
    tool: "class-reconstruct",
    startDirectory: directory,
    profiles,
    overrides,
    schema,
    pathAnchors: (root) => ({
      "datasets.gameAssembly": root,
      "datasets.idaDatabase": root,
      "datasets.il2cppDatabase": root,
      "datasets.cpp2ilOutput": root,
      "datasets.managedDir": root,
      "datasets.unityDatabase": root,
      "datasets.decompiledRoot": root,
      "mcpReconstruct.sourceRoot": root,
      "opencode.binary": root,
      "opencode.tempRoot": root,
      "classReconstruct.checkerDll": root,
      "classReconstruct.output": root,
      "classReconstruct.agentDir": root,
    }),
  });

  const { game, mcp, datasets, mcpReconstruct, opencode, classReconstruct } = loaded;
  const managedDir = datasets.managedDir ??
    (game.dataDir ? join(repoRoot, "original", "files", game.dataDir, "Managed") : null);
  const sourceRoot = mcpReconstruct?.sourceRoot ?? join(datasets.decompiledRoot, classReconstruct.assembly);
  const layout: GameLayout = {
    componentDirectory: mcpReconstructDirectory,
    repoRoot,
    scriptingBackend: game.scriptingBackend,
    gameAssembly: datasets.gameAssembly ?? null,
    idaDatabase: datasets.idaDatabase ?? null,
    il2cppDatabase: datasets.il2cppDatabase ?? null,
    cpp2ilOutput: datasets.cpp2ilOutput ?? null,
    managedDir,
    unityDatabase: datasets.unityDatabase ?? null,
    decompiledRoot: datasets.decompiledRoot,
    sourceRoot,
  };
  const hexraysHelpers: HexRaysHelpers = mcpReconstruct?.hexraysHelpers ?? {
    ...emptyHexRaysHelpers,
    gcWriteBarrierGlobals: [],
  };

  return {
    game,
    model: classReconstruct.model,
    assembly: classReconstruct.assembly,
    concurrency: classReconstruct.concurrency,
    steps: classReconstruct.steps,
    stepBudget: classReconstruct.stepBudget,
    maxStalledChecks: classReconstruct.maxStalledChecks,
    timeoutMinutes: classReconstruct.timeoutMinutes,
    idaUrl: mcp?.idaPro?.url ?? null,
    decompiledRoot: datasets.decompiledRoot,
    managedDir,
    checkerDll: classReconstruct.checkerDll ?? defaultSfmToolsDll(repoRoot),
    output: classReconstruct.output,
    agentDir: classReconstruct.agentDir ?? defaultAgentDir(repoRoot, game.scriptingBackend),
    opencode: opencode.binary,
    tempRoot: opencode.tempRoot,
    env: opencode.env,
    providers: opencode.providers,
    types: classReconstruct.types,
    layout,
    hexraysHelpers,
  };
}
