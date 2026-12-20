import { join } from "@std/path";
import { z } from "zod";
import {
  dumpRepoToolConfig,
  type GameIdentity,
  gameIdentitySchema,
  mergeConfigLayers,
  type Override,
  type ScriptingBackend,
  validateSettings,
} from "../lib/config.ts";
import { openCodeSectionSchema, type ProvidersMap } from "../lib/opencode/config.ts";
import { findRepoRoot } from "../lib/paths.ts";
import {
  buildGameLayout,
  type GameLayout,
  hexraysHelpersSchema,
  optionalNonEmptyString,
  reconstructDatasetPathAnchors,
  reconstructDatasetsSchema,
  reconstructMcpConfigSchema,
  validateBackendDatasetConfig,
} from "../lib/reconstruct/config.ts";
import { emptyHexRaysHelpers, type HexRaysHelpers } from "../lib/reconstruct/hexrays.ts";
import { fullTypeName } from "../lib/reconstruct/types.ts";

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
  const name = backend === "mono" ? "reconstruct-mono" : "reconstruct-il2cpp";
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
  output: z.string().trim().min(1),
  agentDir: optionalNonEmptyString,
  types: z.array(fullTypeName).min(1),
}).refine((config) => new Set(config.types).size === config.types.length, {
  message: "types must be unique",
  path: ["types"],
});

const schema = z.object({
  game: gameIdentitySchema.extend({
    dataDir: optionalNonEmptyString,
  }),
  mcp: reconstructMcpConfigSchema,
  datasets: reconstructDatasetsSchema,
  mcpReconstruct: z.object({
    sourceRoot: optionalNonEmptyString,
    workRoot: optionalNonEmptyString,
    hexraysHelpers: hexraysHelpersSchema,
  }).optional(),
  opencode: openCodeSectionSchema,
  classReconstruct: sectionSchema,
}).superRefine((cfg, ctx) => validateBackendDatasetConfig(cfg, ctx));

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
  managedDir: string | null;
  output: string;
  agentDir: string;
  opencode: string;
  tempRoot: string;
  workRoot: string;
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
  const repoRoot = await findRepoRoot(directory);
  const [classBase, mcpBase] = await Promise.all([
    dumpRepoToolConfig("class-reconstruct", repoRoot),
    dumpRepoToolConfig("mcp-reconstruct", repoRoot),
  ]);
  const baseLayer = mcpBase.mcpReconstruct !== undefined
    ? { ...classBase, mcpReconstruct: mcpBase.mcpReconstruct }
    : classBase;

  const anchors = {
    ...reconstructDatasetPathAnchors(repoRoot),
    "mcpReconstruct.sourceRoot": repoRoot,
    "mcpReconstruct.workRoot": repoRoot,
    "opencode.binary": repoRoot,
    "opencode.tempRoot": repoRoot,
    "classReconstruct.output": repoRoot,
    "classReconstruct.agentDir": repoRoot,
  };
  const merged = await mergeConfigLayers(baseLayer, anchors, profiles, overrides);
  const loaded = validateSettings(schema, merged);

  const { game, mcp, datasets, mcpReconstruct, opencode, classReconstruct } = loaded;
  const layout = buildGameLayout({
    repoRoot,
    scriptingBackend: game.scriptingBackend,
    dataDir: game.dataDir,
    assembly: classReconstruct.assembly,
    sourceRootOverride: mcpReconstruct?.sourceRoot,
    datasets,
  });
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
    managedDir: layout.managedDir,
    output: classReconstruct.output,
    agentDir: classReconstruct.agentDir ?? defaultAgentDir(repoRoot, game.scriptingBackend),
    opencode: opencode.binary,
    tempRoot: opencode.tempRoot,
    workRoot: mcpReconstruct?.workRoot ?? join(repoRoot, "tools", "deno", "mcp-reconstruct"),
    env: opencode.env,
    providers: opencode.providers,
    types: classReconstruct.types,
    layout,
    hexraysHelpers,
  };
}
