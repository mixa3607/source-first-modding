import { join } from "@std/path";
import { z } from "zod";
import { type GameIdentity, gameIdentitySchema, loadRepoToolConfigWithRoot, type Override } from "../lib/config.ts";
import { openCodeSectionSchema, type ProvidersMap } from "../lib/opencode/config.ts";
import { relativePathSchema } from "../lib/paths.ts";
import { pathPrefixSchema, validateAllAndPrefixSelection } from "../lib/prefix_filter.ts";

const directory = import.meta.dirname!;

const relativeCsPath = relativePathSchema.refine(
  (value) => value.endsWith(".cs"),
  "Expected a normalized relative .cs path under the target assembly (e.g. Scripts/Base/GameEvent.cs)",
);

const sectionSchema = z
  .strictObject({
    model: z.string().trim().min(1),
    assembly: z.string().trim().min(1),
    concurrency: z.number().int().min(1).max(64),
    verifyConcurrency: z.number().int().min(1).max(32),
    steps: z.number().int().min(1).max(100),
    timeoutMinutes: z.number().int().min(1).max(240),
    project: z.string().trim().min(1).nullable().optional(),
    agentDir: z.string().trim().min(1),
    output: z.string().trim().min(1),
    renameObfuscatedPrivateMembers: z.boolean(),
    maxIncomingNeighbors: z.number().int().min(0).max(100),
    all: z.boolean(),
    files: z.array(relativeCsPath),
    includePrefixes: z.array(pathPrefixSchema).default([]),
    excludePrefixes: z.array(pathPrefixSchema).default([]),
  })
  .superRefine((config, ctx) => {
    validateAllAndPrefixSelection(
      {
        all: config.all,
        items: config.files,
        includePrefixes: config.includePrefixes,
        excludePrefixes: config.excludePrefixes,
      },
      ctx,
      {
        itemsKey: "files",
        itemDescription: "relative .cs path",
        requireAllForPrefixes: true,
      },
    );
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
  repoRoot: string;
  game: GameIdentity;
  model: string;
  assembly: string;
  concurrency: number;
  verifyConcurrency: number;
  steps: number;
  timeoutMinutes: number;
  project: string;
  agentDir: string;
  output: string;
  opencode: string;
  tempRoot: string;
  renameObfuscatedPrivateMembers: boolean;
  maxIncomingNeighbors: number;
  all: boolean;
  files: string[];
  includePrefixes: string[];
  excludePrefixes: string[];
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
      "classPolish.project": root,
      "classPolish.agentDir": root,
      "classPolish.output": root,
    }),
  });

  const { game, datasets, opencode, classPolish } = loaded;
  const project = classPolish.project ??
    join(datasets.reconstructedRoot, classPolish.assembly, `${classPolish.assembly}.csproj`);

  return {
    repoRoot,
    game,
    model: classPolish.model,
    assembly: classPolish.assembly,
    concurrency: classPolish.concurrency,
    verifyConcurrency: classPolish.verifyConcurrency,
    steps: classPolish.steps,
    timeoutMinutes: classPolish.timeoutMinutes,
    project,
    agentDir: classPolish.agentDir,
    output: classPolish.output,
    opencode: opencode.binary,
    tempRoot: opencode.tempRoot,
    renameObfuscatedPrivateMembers: classPolish.renameObfuscatedPrivateMembers,
    maxIncomingNeighbors: classPolish.maxIncomingNeighbors,
    all: classPolish.all,
    files: classPolish.files,
    includePrefixes: classPolish.includePrefixes,
    excludePrefixes: classPolish.excludePrefixes,
    env: opencode.env,
    providers: opencode.providers,
  };
}
