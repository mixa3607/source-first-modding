import { resolve } from "@std/path";
import { z } from "zod";
import { defaultSfmToolsDll, loadRepoToolConfig, type Override } from "../lib/config.ts";
import { findRepoRoot } from "../lib/paths.ts";

const directory = import.meta.dirname!;

const relativePath = z
  .string()
  .trim()
  .min(1)
  .refine(
    (value) =>
      !value.startsWith("/") &&
      !value.includes("\\") &&
      !value.split("/").some((part) => part === "" || part === "." || part === ".."),
    "Expected a normalized relative path without '..'",
  );

const localAssemblySchema = z.strictObject({
  name: z.string().trim().min(1),
  sourceDir: z.string().trim().min(1).nullable().optional(),
  destDir: relativePath,
  stubDll: relativePath.nullable().optional(),
  references: z.array(z.string().trim().min(1)).default([]),
  allowUnsafeCode: z.boolean().default(false),
  autoReferenced: z.boolean().default(true),
});

const rebindPluginSchema = z.strictObject({
  dll: relativePath,
  allowUnresolved: z.boolean().default(false),
});

const externalPluginSchema = z.strictObject({
  source: z.string().trim().min(1),
  dest: relativePath,
  preserveMeta: z.boolean().default(true),
});

const packagePrefixSchema = z
  .string()
  .trim()
  .min(1)
  .refine(
    (value) => !value.includes("/") && !value.includes("\\") && !value.includes(".."),
    "Expected a package directory name prefix without path separators or '..'",
  );

const unpackPackageResourceSchema = z.strictObject({
  packagePrefix: packagePrefixSchema,
  unitypackageGlob: z.string().trim().min(1),
  includePrefix: relativePath,
});

export const phaseSchema = z.enum(["all", "prepare", "resolve-packages", "rebind", "verify-compile"]);
export type BootstrapPhase = z.infer<typeof phaseSchema>;

export const bootstrapSectionSchema = z.strictObject({
  targetDir: z.string().trim().min(1).nullable().optional(),
  templateDir: z.string().trim().min(1),
  primaryAssembly: z.string().trim().min(1).nullable().default("Assembly-CSharp"),
  primaryAssemblyDest: relativePath.default("Assets/Scripts/Assembly-CSharp"),
  excludeFiles: z.array(z.string().trim().min(1)).default([]),
  excludeAssets: z.array(z.string().trim().min(1)).default([]),
  packages: z.record(z.string().trim().min(1), z.string().trim().min(1)).default({}),
  localAssemblies: z.array(localAssemblySchema).default([]),
  externalPlugins: z.array(externalPluginSchema).default([]),
  rebindPlugins: z.array(rebindPluginSchema).default([]),
  removePlugins: z.array(relativePath).default([]),
  unpackPackageResources: z.array(unpackPackageResourceSchema).default([]),
  remapShaders: z.boolean().default(true),
  dummyShaderDirs: z.array(relativePath).default(["Assets/Shader"]),
  dedupDummyShaders: z.boolean().default(false),
  remapComputes: z.boolean().default(false),
  dummyComputeDirs: z.array(relativePath).default([]),
  fixSerializeRefV1: z.boolean().default(false),
  urpMaterialVersion: z.number().int().positive().nullable().optional(),
  unityExe: z.string().trim().min(1).nullable().optional(),
  sfmToolsDll: z.string().trim().min(1).nullable().optional(),
  phase: phaseSchema.default("all"),
  dryRun: z.boolean().default(false),
});

const schema = z.object({
  game: z.object({
    name: z.string().trim().min(1),
    version: z.string().trim().min(1),
    unityVersion: z.string().trim().min(1),
    langVersion: z.string().trim().min(1).optional(),
  }),
  datasets: z.object({
    exportedProjectDir: z.string().trim().min(1),
    loweredRoot: z.string().trim().min(1),
  }),
  unityProject: z.object({
    repo: z.string().trim().min(1).nullable().optional(),
    branch: z.string().trim().min(1).nullable().optional(),
    localDir: z.string().trim().min(1).nullable().optional(),
  }).optional(),
  unityProjectBootstrap: bootstrapSectionSchema,
});

export type LocalAssemblySpec = z.infer<typeof localAssemblySchema>;
export type RebindPluginSpec = z.infer<typeof rebindPluginSchema>;
export type ExternalPluginSpec = z.infer<typeof externalPluginSchema>;
export type UnpackPackageResourceSpec = z.infer<typeof unpackPackageResourceSchema>;

export interface UnityBootstrapConfig {
  repoRoot: string;
  game: {
    name: string;
    version: string;
    unityVersion: string;
    langVersion?: string;
  };
  targetDir: string;
  exportedProjectDir: string;
  loweredRoot: string;
  templateDir: string;
  primaryAssembly: string | null;
  primaryAssemblyDest: string;
  excludeFiles: string[];
  excludeAssets: string[];
  packages: Record<string, string>;
  localAssemblies: LocalAssemblySpec[];
  externalPlugins: ExternalPluginSpec[];
  rebindPlugins: RebindPluginSpec[];
  removePlugins: string[];
  unpackPackageResources: UnpackPackageResourceSpec[];
  remapShaders: boolean;
  dummyShaderDirs: string[];
  dedupDummyShaders: boolean;
  remapComputes: boolean;
  dummyComputeDirs: string[];
  fixSerializeRefV1: boolean;
  urpMaterialVersion: number | null;
  unityExe: string | null;
  sfmToolsDll: string;
  phase: BootstrapPhase;
  dryRun: boolean;
}

export async function loadConfig(
  profiles: string[] = [],
  overrides: Override[] = [],
): Promise<UnityBootstrapConfig> {
  const repoRoot = await findRepoRoot(directory);
  const loaded = await loadRepoToolConfig({
    tool: "unity-project-bootstrap",
    startDirectory: directory,
    profiles,
    overrides,
    schema,
    pathAnchors: (root) => ({
      "datasets.exportedProjectDir": root,
      "datasets.loweredRoot": root,
      "unityProject.localDir": root,
      "unityProjectBootstrap.targetDir": root,
      "unityProjectBootstrap.templateDir": root,
      "unityProjectBootstrap.unityExe": root,
      "unityProjectBootstrap.sfmToolsDll": root,
    }),
  });

  const { game, datasets, unityProject, unityProjectBootstrap: section } = loaded;
  const targetDir = section.targetDir ?? unityProject?.localDir;
  if (!targetDir) {
    throw new Error(
      "Missing target Unity project directory. Set unityProject.localDir in game.local.yaml or unityProjectBootstrap.targetDir.",
    );
  }

  return {
    repoRoot,
    game,
    targetDir,
    exportedProjectDir: datasets.exportedProjectDir,
    loweredRoot: datasets.loweredRoot,
    templateDir: section.templateDir,
    primaryAssembly: section.primaryAssembly,
    primaryAssemblyDest: section.primaryAssemblyDest,
    excludeFiles: section.excludeFiles,
    excludeAssets: section.excludeAssets,
    packages: section.packages,
    localAssemblies: section.localAssemblies,
    externalPlugins: section.externalPlugins.map((ext) => ({
      ...ext,
      source: resolve(repoRoot, ext.source),
    })),
    rebindPlugins: section.rebindPlugins,
    removePlugins: section.removePlugins,
    unpackPackageResources: section.unpackPackageResources,
    remapShaders: section.remapShaders,
    dummyShaderDirs: section.dummyShaderDirs,
    dedupDummyShaders: section.dedupDummyShaders,
    remapComputes: section.remapComputes,
    dummyComputeDirs: section.dummyComputeDirs,
    fixSerializeRefV1: section.fixSerializeRefV1,
    urpMaterialVersion: section.urpMaterialVersion ?? null,
    unityExe: section.unityExe ?? null,
    sfmToolsDll: section.sfmToolsDll ?? defaultSfmToolsDll(repoRoot),
    phase: section.phase,
    dryRun: section.dryRun,
  };
}
