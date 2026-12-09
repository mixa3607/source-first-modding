import { z } from "zod";
import { defaultSfmToolsDll, httpUrl, loadRepoToolConfig, type Override } from "../lib/config.ts";
import { type GameIdentity, gameIdentitySchema, openCodeSectionSchema, type ProvidersMap } from "../lib/opencode.ts";
import { findRepoRoot } from "../lib/paths.ts";
import { fullTypeName } from "../lib/reconstruction.ts";

const directory = import.meta.dirname!;

const sectionSchema = z.strictObject({
  model: z.string().trim().min(1),
  assembly: z.string().trim().min(1).default("Assembly-CSharp"),
  concurrency: z.number().int().min(1).max(64),
  steps: z.number().int().min(1).max(1000),
  timeoutMinutes: z.number().int().min(1).max(1440),
  checkerDll: z.string().trim().min(1).nullable().optional(),
  output: z.string().trim().min(1),
  agentDir: z.string().trim().min(1),
  types: z.array(fullTypeName).min(1),
}).refine((config) => new Set(config.types).size === config.types.length, {
  message: "types must be unique",
  path: ["types"],
});

const schema = z.object({
  game: gameIdentitySchema,
  mcp: z.object({
    idaPro: z.strictObject({
      url: httpUrl,
    }),
  }),
  datasets: z.object({
    decompiledRoot: z.string().trim().min(1),
  }),
  opencode: openCodeSectionSchema,
  classReconstruct: sectionSchema,
});

export interface ClassReconstructConfig {
  game: GameIdentity;
  model: string;
  assembly: string;
  concurrency: number;
  steps: number;
  timeoutMinutes: number;
  idaUrl: string;
  decompiledRoot: string;
  checkerDll: string;
  output: string;
  agentDir: string;
  opencode: string;
  tempRoot: string;
  env: Record<string, string>;
  providers: ProvidersMap;
  types: string[];
}

export async function loadConfig(
  profiles: string[] = [],
  overrides: Override[] = [],
): Promise<ClassReconstructConfig> {
  const repoRoot = await findRepoRoot(directory);
  const loaded = await loadRepoToolConfig({
    tool: "class-reconstruct",
    startDirectory: directory,
    profiles,
    overrides,
    schema,
    pathAnchors: (root) => ({
      "datasets.decompiledRoot": root,
      "opencode.binary": root,
      "opencode.tempRoot": root,
      "classReconstruct.checkerDll": root,
      "classReconstruct.output": root,
      "classReconstruct.agentDir": root,
    }),
  });

  const { game, mcp, datasets, opencode, classReconstruct } = loaded;
  return {
    game,
    model: classReconstruct.model,
    assembly: classReconstruct.assembly,
    concurrency: classReconstruct.concurrency,
    steps: classReconstruct.steps,
    timeoutMinutes: classReconstruct.timeoutMinutes,
    idaUrl: mcp.idaPro.url,
    decompiledRoot: datasets.decompiledRoot,
    checkerDll: classReconstruct.checkerDll ?? defaultSfmToolsDll(repoRoot),
    output: classReconstruct.output,
    agentDir: classReconstruct.agentDir,
    opencode: opencode.binary,
    tempRoot: opencode.tempRoot,
    env: opencode.env,
    providers: opencode.providers,
    types: classReconstruct.types,
  };
}
