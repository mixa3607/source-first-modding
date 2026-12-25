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
import { typePrefixSchema, validateAllAndPrefixSelection } from "../lib/prefix_filter.ts";
import {
  buildGameLayout,
  type GameLayout,
  kunaConfigSchema,
  optionalNonEmptyString,
  reconstructDatasetPathAnchors,
  reconstructDatasetsSchema,
  validateBackendDatasetConfig,
} from "../lib/reconstruct/config.ts";
import { fullTypeName } from "../lib/reconstruct/types.ts";

const directory = import.meta.dirname!;

export const stepBudgetSchema = z.strictObject({
  base: z.number().min(0).max(1000),
  perKb: z.number().min(0).max(100),
  min: z.number().int().min(1).max(1000),
  max: z.number().int().min(1).max(1000),
}).refine((budget) => budget.min <= budget.max, {
  message: "stepBudget.min must be <= stepBudget.max",
  path: ["min"],
});

export type StepBudgetConfig = z.infer<typeof stepBudgetSchema>;

export function resolveTaskSteps(
  sourceBytes: number,
  fixedSteps: number | null,
  budget: StepBudgetConfig,
): number {
  if (fixedSteps !== null) return fixedSteps;
  const computed = Math.ceil(budget.base + (Math.max(0, sourceBytes) / 1024) * budget.perKb);
  return Math.min(budget.max, Math.max(budget.min, computed));
}

export function defaultAgentDir(repoRoot: string, backend: ScriptingBackend): string {
  const name = backend === "mono" ? "reconstruct-mono" : "reconstruct-il2cpp";
  return join(repoRoot, "tools", "deno", "class-reconstruct", "agents", name);
}

const sectionSchema = z
  .strictObject({
    model: z.string().trim().min(1),
    assembly: z.string().trim().min(1),
    concurrency: z.number().int().min(1).max(64),
    steps: z.number().int().min(1).max(1000).nullable(),
    stepBudget: stepBudgetSchema,
    maxStalledChecks: z.number().int().min(0).max(100),
    timeoutMinutes: z.number().int().min(1).max(1440),
    output: z.string().trim().min(1),
    agentDir: optionalNonEmptyString,
    all: z.boolean().default(false),
    types: z.array(fullTypeName).default([]),
    includePrefixes: z.array(typePrefixSchema).default([]),
    excludePrefixes: z.array(typePrefixSchema).default([]),
  })
  .superRefine((config, ctx) => {
    validateAllAndPrefixSelection(
      {
        all: config.all,
        items: config.types,
        includePrefixes: config.includePrefixes,
        excludePrefixes: config.excludePrefixes,
      },
      ctx,
      {
        itemsKey: "types",
        itemDescription: "fully-qualified type",
      },
    );
  });

const schema = z.object({
  game: gameIdentitySchema,
  datasets: reconstructDatasetsSchema,
  kuna: kunaConfigSchema,
  mcpReconstruct: z.object({
    sourceRoot: optionalNonEmptyString,
    workRoot: z.string().trim().min(1),
  }),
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
  managedDir: string | null;
  output: string;
  agentDir: string;
  opencode: string;
  tempRoot: string;
  workRoot: string;
  env: Record<string, string>;
  providers: ProvidersMap;
  all: boolean;
  types: string[];
  includePrefixes: string[];
  excludePrefixes: string[];
  layout: GameLayout;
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

  const { game, datasets, kuna, mcpReconstruct, opencode, classReconstruct } = loaded;
  const layout = buildGameLayout({
    repoRoot,
    scriptingBackend: game.scriptingBackend,
    assembly: classReconstruct.assembly,
    sourceRootOverride: mcpReconstruct.sourceRoot,
    datasets,
    kuna,
  });

  return {
    game,
    model: classReconstruct.model,
    assembly: classReconstruct.assembly,
    concurrency: classReconstruct.concurrency,
    steps: classReconstruct.steps,
    stepBudget: classReconstruct.stepBudget,
    maxStalledChecks: classReconstruct.maxStalledChecks,
    timeoutMinutes: classReconstruct.timeoutMinutes,
    managedDir: layout.managedDir,
    output: classReconstruct.output,
    agentDir: classReconstruct.agentDir ?? defaultAgentDir(repoRoot, game.scriptingBackend),
    opencode: opencode.binary,
    tempRoot: opencode.tempRoot,
    workRoot: mcpReconstruct.workRoot,
    env: opencode.env,
    providers: opencode.providers,
    all: classReconstruct.all,
    types: classReconstruct.types,
    includePrefixes: classReconstruct.includePrefixes,
    excludePrefixes: classReconstruct.excludePrefixes,
    layout,
  };
}
