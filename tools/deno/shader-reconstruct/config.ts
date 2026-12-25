import { dirname, join } from "@std/path";
import { z } from "zod";
import { type GameIdentity, gameIdentitySchema, loadRepoToolConfigWithRoot, type Override } from "../lib/config.ts";
import { openCodeSectionSchema, type ProvidersMap } from "../lib/opencode/config.ts";
import { toHostPath } from "../lib/paths.ts";

const directory = import.meta.dirname!;

const sectionSchema = z
  .strictObject({
    kind: z.enum(["shader", "compute"]).default("shader"),
    model: z.string().trim().min(1),
    concurrency: z.number().int().min(1).max(32),
    verifyConcurrency: z.number().int().min(1).max(16),
    steps: z.number().int().min(1).max(100),
    timeoutMinutes: z.number().int().min(1).max(240),
    agentDir: z.string().trim().min(1),
    computeAgentDir: z.string().trim().min(1).default("tools/deno/shader-reconstruct/agents/compute-reconstruct"),
    output: z.string().trim().min(1),
    unityDir: z.string().trim().min(1).nullable(),
    decompiler: z.string().trim().min(1).nullable(),
    checkTimeoutSeconds: z.number().int().min(10).max(600),
    writeToProject: z.boolean(),
    writeToOverrides: z.boolean(),
    overridesDir: z.string().trim().min(1).nullable(),
    computesOverridesDir: z.string().trim().min(1).nullable().default(null),
    namePrefixes: z.array(z.string().trim().min(1)),
    shaders: z.array(z.string().trim().min(1)),
    computes: z.array(z.string().trim().min(1)).default([]),
  });

const schema = z.object({
  game: gameIdentitySchema,
  datasets: z.object({
    unityDatabase: z.string().trim().min(1),
    exportedProjectDir: z.string().trim().min(1).optional(),
    polishedRoot: z.string().trim().min(1),
    reconstructedShadersRoot: z.string().trim().min(1),
  }),
  unityProject: z.object({
    localDir: z.string().trim().min(1).nullable().optional(),
    unityExe: z.string().trim().min(1).nullable().optional(),
  }).optional(),
  opencode: openCodeSectionSchema,
  shaderReconstruct: sectionSchema,
});

export type ReconstructKind = "shader" | "compute";

export interface ShaderReconstructConfig {
  repoRoot: string;
  game: GameIdentity;
  kind: ReconstructKind;
  model: string;
  concurrency: number;
  verifyConcurrency: number;
  steps: number;
  timeoutMinutes: number;
  agentDir: string;
  computeAgentDir: string;
  output: string;
  unityDatabase: string;
  primaryRoot: string;
  exportedProjectDir: string;
  polishedCsDir: string;
  overridesDir: string;
  computesOverridesDir: string;
  unityProjectDir: string | null;
  unityDir: string | null;
  decompiler: string | null;
  checkTimeoutSeconds: number;
  writeToProject: boolean;
  writeToOverrides: boolean;
  namePrefixes: string[];
  shaders: string[];
  computes: string[];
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
      "datasets.exportedProjectDir": root,
      "datasets.polishedRoot": root,
      "datasets.reconstructedShadersRoot": root,
      "unityProject.localDir": root,
      "opencode.binary": root,
      "opencode.tempRoot": root,
      "shaderReconstruct.agentDir": root,
      "shaderReconstruct.computeAgentDir": root,
      "shaderReconstruct.output": root,
      "shaderReconstruct.overridesDir": root,
      "shaderReconstruct.computesOverridesDir": root,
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
    : datasets.reconstructedShadersRoot;
  const computesOverridesDir = shaderReconstruct.computesOverridesDir
    ? await toHostPath(shaderReconstruct.computesOverridesDir, repoRoot)
    : join(dirname(overridesDir.replace(/[\\/]+$/, "")), "computes");
  const primaryRoot = dirname(datasets.unityDatabase);
  const exportedProjectDir = datasets.exportedProjectDir
    ? await toHostPath(datasets.exportedProjectDir, repoRoot)
    : join(primaryRoot, "unity-project", "ExportedProject");

  if (
    shaderReconstruct.kind === "shader" &&
    shaderReconstruct.namePrefixes.length === 0 &&
    shaderReconstruct.shaders.length === 0 &&
    !unityProjectDir
  ) {
    throw new Error(
      "Provide shaderReconstruct.shaders / shaderReconstruct.namePrefixes, or configure unityProject.localDir to auto-discover remaining DummyShader files.",
    );
  }
  if (
    shaderReconstruct.kind === "compute" &&
    shaderReconstruct.namePrefixes.length === 0 &&
    shaderReconstruct.computes.length === 0 &&
    !unityProjectDir
  ) {
    throw new Error(
      "Provide shaderReconstruct.computes / shaderReconstruct.namePrefixes, or configure unityProject.localDir to auto-discover remaining dummy ComputeShader .asset files.",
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
    kind: shaderReconstruct.kind,
    model: shaderReconstruct.model,
    concurrency: shaderReconstruct.concurrency,
    verifyConcurrency: Math.min(shaderReconstruct.verifyConcurrency, shaderReconstruct.concurrency),
    steps: shaderReconstruct.steps,
    timeoutMinutes: shaderReconstruct.timeoutMinutes,
    agentDir: shaderReconstruct.agentDir,
    computeAgentDir: shaderReconstruct.computeAgentDir,
    output: shaderReconstruct.output,
    unityDatabase: datasets.unityDatabase,
    primaryRoot,
    exportedProjectDir,
    polishedCsDir: datasets.polishedRoot,
    overridesDir,
    computesOverridesDir,
    unityProjectDir,
    unityDir,
    decompiler: shaderReconstruct.decompiler,
    checkTimeoutSeconds: shaderReconstruct.checkTimeoutSeconds,
    writeToProject: shaderReconstruct.writeToProject,
    writeToOverrides: shaderReconstruct.writeToOverrides,
    namePrefixes: shaderReconstruct.namePrefixes,
    shaders: shaderReconstruct.shaders,
    computes: shaderReconstruct.computes,
    opencode: opencode.binary,
    tempRoot: opencode.tempRoot,
    env: opencode.env,
    providers: opencode.providers,
  };
}
