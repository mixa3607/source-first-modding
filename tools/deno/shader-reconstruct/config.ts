import { dirname, isAbsolute, join, resolve } from "@std/path";
import { z } from "zod";
import { type GameIdentity, gameIdentitySchema, loadRepoToolConfigWithRoot, type Override } from "../lib/config.ts";
import { openCodeSectionSchema, type ProvidersMap } from "../lib/opencode/config.ts";

const directory = import.meta.dirname!;

const sectionSchema = z
  .strictObject({
    model: z.string().trim().min(1),
    concurrency: z.number().int().min(1).max(32),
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

function resolveHostPath(path: string, repoRoot: string): string {
  const winDrive = path.match(/^([A-Za-z]):[\\/](.*)$/);
  if (winDrive && Deno.build.os === "linux") {
    return `/mnt/${winDrive[1].toLowerCase()}/${winDrive[2].replaceAll("\\", "/")}`;
  }
  return isAbsolute(path) ? path : resolve(repoRoot, path);
}

function inferUnityRootFromExe(unityExe: string | null | undefined, repoRoot: string): string | null {
  if (!unityExe) return null;
  // .../2022.3.62f2/Editor/Unity.exe -> .../2022.3.62f2
  const hostExe = resolveHostPath(unityExe, repoRoot).replaceAll("\\", "/");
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
      "opencode.binary": root,
      "opencode.tempRoot": root,
      "shaderReconstruct.agentDir": root,
      "shaderReconstruct.output": root,
      "shaderReconstruct.overridesDir": root,
      "shaderReconstruct.decompiler": root,
    }),
  });

  const { game, datasets, unityProject, opencode, shaderReconstruct } = loaded;
  const unityDir = shaderReconstruct.unityDir
    ? resolveHostPath(shaderReconstruct.unityDir, repoRoot)
    : inferUnityRootFromExe(unityProject?.unityExe, repoRoot);
  const unityProjectDir = unityProject?.localDir ? resolveHostPath(unityProject.localDir, repoRoot) : null;
  const overridesDir = shaderReconstruct.overridesDir
    ? resolveHostPath(shaderReconstruct.overridesDir, repoRoot)
    : datasets.reconstructedShadersRoot ?? join(repoRoot, "extracted", "reconstructed-shaders", "overrides");

  if (shaderReconstruct.namePrefixes.length === 0 && shaderReconstruct.shaders.length === 0 && !unityProjectDir) {
    throw new Error(
      "Provide shaderReconstruct.shaders / shaderReconstruct.namePrefixes, or configure unityProject.localDir to auto-discover remaining DummyShader files.",
    );
  }

  return {
    repoRoot,
    game,
    model: shaderReconstruct.model,
    concurrency: shaderReconstruct.concurrency,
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
