import { join } from "@std/path";
import { z } from "zod";
import {
  defaultSfmToolsDll,
  type GameIdentity,
  gameIdentitySchema,
  loadRepoToolConfigWithRoot,
  type Override,
} from "../lib/config.ts";
import { openCodeSectionSchema, type ProvidersMap } from "../lib/opencode.ts";

const directory = import.meta.dirname!;

const relativeCsPath = z
  .string()
  .trim()
  .min(1)
  .refine(
    (value) =>
      value.endsWith(".cs") &&
      !value.startsWith("/") &&
      !value.includes("\\") &&
      !value.split("/").some((part) => part === "" || part === "." || part === ".."),
    "Expected a normalized relative .cs path under the target assembly (e.g. Scripts/Base/GameEvent.cs)",
  );

const sectionSchema = z
  .strictObject({
    model: z.string().trim().min(1),
    assembly: z.string().trim().min(1).default("Assembly-CSharp"),
    concurrency: z.number().int().min(1).max(64),
    verifyConcurrency: z.number().int().min(1).max(32).default(4),
    steps: z.number().int().min(1).max(100),
    timeoutMinutes: z.number().int().min(1).max(240),
    sfmToolsDll: z.string().trim().min(1).nullable().optional(),
    project: z.string().trim().min(1).nullable().optional(),
    agentDir: z.string().trim().min(1),
    output: z.string().trim().min(1),
    forbidNonPrivateParams: z.boolean().default(false),
    renameObfuscatedPrivateMembers: z.boolean().default(false),
    maxIncomingNeighbors: z.number().int().min(0).max(100).default(20),
    all: z.boolean().default(false),
    files: z.array(relativeCsPath).default([]),
  })
  .superRefine((config, ctx) => {
    if (config.all && config.files.length > 0) {
      ctx.addIssue({
        code: "custom",
        path: ["files"],
        message: "Cannot combine all=true with an explicit files list",
      });
    }
    if (!config.all && config.files.length === 0) {
      ctx.addIssue({
        code: "custom",
        path: ["files"],
        message: "Set all=true or provide at least one relative .cs path in files",
      });
    }
    if (new Set(config.files).size !== config.files.length) {
      ctx.addIssue({
        code: "custom",
        path: ["files"],
        message: "files must be unique",
      });
    }
  });

const schema = z.object({
  game: gameIdentitySchema,
  datasets: z.object({
    reconstructedRoot: z.string().trim().min(1),
  }),
  opencode: openCodeSectionSchema,
  classPolish: sectionSchema,
});

export interface ClassPolishConfig {
  game: GameIdentity;
  model: string;
  assembly: string;
  concurrency: number;
  verifyConcurrency: number;
  steps: number;
  timeoutMinutes: number;
  sfmToolsDll: string;
  project: string;
  agentDir: string;
  output: string;
  opencode: string;
  tempRoot: string;
  forbidNonPrivateParams: boolean;
  renameObfuscatedPrivateMembers: boolean;
  maxIncomingNeighbors: number;
  all: boolean;
  files: string[];
  env: Record<string, string>;
  providers: ProvidersMap;
}

export async function loadConfig(
  profiles: string[] = [],
  overrides: Override[] = [],
): Promise<ClassPolishConfig> {
  const { repoRoot, config: loaded } = await loadRepoToolConfigWithRoot({
    tool: "class-polish",
    startDirectory: directory,
    profiles,
    overrides,
    schema,
    pathAnchors: (root) => ({
      "datasets.reconstructedRoot": root,
      "opencode.binary": root,
      "opencode.tempRoot": root,
      "classPolish.sfmToolsDll": root,
      "classPolish.project": root,
      "classPolish.agentDir": root,
      "classPolish.output": root,
    }),
  });

  const { game, datasets, opencode, classPolish } = loaded;
  const project = classPolish.project ??
    join(datasets.reconstructedRoot, classPolish.assembly, `${classPolish.assembly}.csproj`);

  return {
    game,
    model: classPolish.model,
    assembly: classPolish.assembly,
    concurrency: classPolish.concurrency,
    verifyConcurrency: classPolish.verifyConcurrency,
    steps: classPolish.steps,
    timeoutMinutes: classPolish.timeoutMinutes,
    sfmToolsDll: classPolish.sfmToolsDll ?? defaultSfmToolsDll(repoRoot),
    project,
    agentDir: classPolish.agentDir,
    output: classPolish.output,
    opencode: opencode.binary,
    tempRoot: opencode.tempRoot,
    forbidNonPrivateParams: classPolish.forbidNonPrivateParams,
    renameObfuscatedPrivateMembers: classPolish.renameObfuscatedPrivateMembers,
    maxIncomingNeighbors: classPolish.maxIncomingNeighbors,
    all: classPolish.all,
    files: classPolish.files,
    env: opencode.env,
    providers: opencode.providers,
  };
}
