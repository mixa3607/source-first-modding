import { dirname, join } from "@std/path";
import { z } from "zod";
import { type GameIdentity, gameIdentitySchema, loadRepoToolConfigWithRoot, type Override } from "../lib/config.ts";
import { openCodeSectionSchema, type ProvidersMap } from "../lib/opencode/config.ts";
import { toHostPath } from "../lib/paths.ts";

const directory = import.meta.dirname!;

const sectionSchema = z
  .strictObject({
    model: z.string().trim().min(1),
    concurrency: z.number().int().min(1).max(32),
    verifyConcurrency: z.number().int().min(1).max(16).optional(),
    steps: z.number().int().min(1).max(100),
    timeoutMinutes: z.number().int().min(1).max(240),
    agentDir: z.string().trim().min(1),
    output: z.string().trim().min(1),
    unityDir: z.string().trim().min(1).nullable().optional(),
    decompiler: z.string().trim().min(1).nullable().optional(),
    checkTimeoutSeconds: z.number().int().min(10).max(600).default(60),
    writeToProject: z.boolean().default(false),
    writeToOverrides: z.boolean().default(false),
    overridesDir: z.string().trim().min(1).nullable().optional(),
    namePrefixes: z.array(z.string().trim().min(1)).default([]),
    shaders: z.array(z.string().trim().min(1)).default([]),
  });

const schema = z.object({
  game: gameIdentitySchema,
  datasets: z.object({
    unityDatabase: z.string().trim().min(1),
    polishedRoot: z.string().trim().min(1).optional(),
    reconstructedShadersRoot: z.string().trim().min(1).optional(),
  }),
  unityProject: z.object({
    localDir: z.string().trim().min(1).nullable().optional(),
    unityExe: z.string().trim().min(1).nullable().optional(),
  }).optional(),
  opencode: openCodeSectionSchema,
  shaderReconstruct: sectionSchema,
});

export interface ShaderReconstructConfig {
  repoRoot: string;
  game: GameIdentity;
  model: string;
  concurrency: number;
  verifyConcurrency: number;
  steps: number;
  timeoutMinutes: number;
  agentDir: string;
  output: string;
  unityDatabase: string;
  primaryRoot: string;
  polishedCsDir: string;
  overridesDir: string;
  unityProjectDir: string | null;
  unityDir: string | null;
  decompiler: string | null;
  checkTimeoutSeconds: number;
  writeToProject: boolean;
  writeToOverrides: boolean;
  namePrefixes: string[];
  shaders: string[];
  opencode: string;
  tempRoot: string;
  env: Record<string, string>;
  providers: ProvidersMap;
}

async function inferUnityRootFromExe(
  unityExe: string | null | undefined,
  repoRoot: string,
): Promise<string | null> {
  if (!unityExe) return null;
  // .../2022.3.62f2/Editor/Unity.exe -> .../2022.3.62f2
  const hostExe = (await toHostPath(unityExe, repoRoot)).replaceAll("\\", "/");
  const editorDir = dirname(hostExe);
  const rootDir = dirname(editorDir);
  return rootDir && rootDir !== "." ? rootDir : null;
}

export async function loadConfig(
  profiles: string[] = [],
  overrides: Override[] = [],
): Promise<ShaderReconstructConfig> {
  const { repoRoot, config: loaded } = await loadRepoToolConfigWithRoot({
    tool: "shader-reconstruct",
    startDirectory: directory,
    profiles,
    overrides,
    schema,
    pathAnchors: (root) => ({
      "datasets.unityDatabase": root,
      "datasets.polishedRoot": root,
      "datasets.reconstructedShadersRoot": root,
      "unityProject.localDir": root,
      "opencode.binary": root,
      "opencode.tempRoot": root,
      "shaderReconstruct.agentDir": root,
      "shaderReconstruct.output": root,
      "shaderReconstruct.overridesDir": root,
      "shaderReconstruct.unityDir": root,
      "shaderReconstruct.decompiler": root,
    }),
  });

  const { game, datasets, unityProject, opencode, shaderReconstruct } = loaded;
  const unityDir = shaderReconstruct.unityDir
    ? await toHostPath(shaderReconstruct.unityDir, repoRoot)
    : await inferUnityRootFromExe(unityProject?.unityExe, repoRoot);
  const unityProjectDir = unityProject?.localDir ? await toHostPath(unityProject.localDir, repoRoot) : null;
  const overridesDir = shaderReconstruct.overridesDir
    ? await toHostPath(shaderReconstruct.overridesDir, repoRoot)
    : datasets.reconstructedShadersRoot ?? join(repoRoot, "extracted", "reconstructed-shaders", "overrides");

  if (shaderReconstruct.namePrefixes.length === 0 && shaderReconstruct.shaders.length === 0 && !unityProjectDir) {
    throw new Error(
      "Provide shaderReconstruct.shaders / shaderReconstruct.namePrefixes, or configure unityProject.localDir to auto-discover remaining DummyShader files.",
    );
  }
  if (shaderReconstruct.writeToProject && !unityProjectDir) {
    throw new Error(
      "shaderReconstruct.writeToProject is true, but unityProject.localDir is not configured.",
    );
  }

  return {
    repoRoot,
    game,
    model: shaderReconstruct.model,
    concurrency: shaderReconstruct.concurrency,
    verifyConcurrency: Math.min(shaderReconstruct.verifyConcurrency ?? 2, shaderReconstruct.concurrency),
    steps: shaderReconstruct.steps,
    timeoutMinutes: shaderReconstruct.timeoutMinutes,
    agentDir: shaderReconstruct.agentDir,
    output: shaderReconstruct.output,
    unityDatabase: datasets.unityDatabase,
    primaryRoot: dirname(datasets.unityDatabase),
    polishedCsDir: datasets.polishedRoot ?? join(repoRoot, "extracted", "polished-cs", "output"),
    overridesDir,
    unityProjectDir,
    unityDir,
    decompiler: shaderReconstruct.decompiler ?? null,
    checkTimeoutSeconds: shaderReconstruct.checkTimeoutSeconds,
    writeToProject: shaderReconstruct.writeToProject,
    writeToOverrides: shaderReconstruct.writeToOverrides,
    namePrefixes: shaderReconstruct.namePrefixes,
    shaders: shaderReconstruct.shaders,
    opencode: opencode.binary,
    tempRoot: opencode.tempRoot,
    env: opencode.env,
    providers: opencode.providers,
  };
}
