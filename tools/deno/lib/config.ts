import { deepMerge } from "@std/collections/deep-merge";
import { dirname, extname, join, resolve } from "@std/path";
import { parse as parseYaml } from "@std/yaml";
import { z } from "zod";
import { findRepoRoot } from "./paths.ts";

type Settings = Record<string, unknown>;
export type Override = [path: string, value: unknown];

const extensions = [".yaml", ".yml", ".json"];
const mergeOptions = { arrays: "replace" } as const;

export const httpUrl = z.url({ protocol: /^https?$/ });

export const gameIdentitySchema = z.object({
  name: z.string().trim().min(1),
  version: z.string().trim().min(1),
  unityVersion: z.string().trim().min(1),
});

export type GameIdentity = z.infer<typeof gameIdentitySchema>;

export interface LayeredConfigOptions<T> {
  basePath: string;
  profiles?: readonly string[];
  overrides?: Iterable<Override>;
  schema: z.ZodType<T>;
  pathAnchors?: Record<string, string>;
}

export interface RepoToolConfigOptions<T> {
  tool: string;
  section?: string;
  startDirectory?: string;
  profiles?: readonly string[];
  overrides?: Iterable<Override>;
  schema: z.ZodType<T>;
  pathAnchors?: Record<string, string> | ((repoRoot: string) => Record<string, string>);
}

function isMapping(value: unknown): value is Settings {
  return value !== null && typeof value === "object" && !Array.isArray(value);
}

export function validateSettings<T>(schema: z.ZodType<T>, settings: Settings): T {
  const parsed = schema.safeParse(settings);
  if (!parsed.success) throw new Error(`Invalid configuration:\n${z.prettifyError(parsed.error)}`);
  return parsed.data;
}

export async function readSettingsFile(path: string): Promise<Settings> {
  const extension = extname(path).toLowerCase();
  if (!extensions.includes(extension)) {
    throw new Error(`Expected a .yaml, .yml or .json configuration file: ${path}`);
  }
  const text = await Deno.readTextFile(path);
  let value: unknown;
  try {
    value = extension === ".json" ? JSON.parse(text) : parseYaml(text);
  } catch (error) {
    throw new Error(`Invalid configuration in ${path}: ${String(error)}`, { cause: error });
  }
  if (value == null) return {};
  if (!isMapping(value)) throw new Error(`Configuration file must contain a mapping: ${path}`);
  return value;
}

export function parseOverrideValue(text: string): unknown {
  if (text.trim() === "") return text;
  try {
    return parseYaml(text);
  } catch {
    return text;
  }
}

export function applyOverrides(settings: Settings, overrides: Iterable<Override>): void {
  for (const [path, value] of overrides) {
    if (value === undefined) continue;
    setValue(settings, parsePath(path), 0, structuredClone(value));
  }
}

async function mergeConfigLayers(
  baseLayer: Settings,
  anchors: Record<string, string>,
  profiles?: readonly string[],
  overrides?: Iterable<Override>,
): Promise<Settings> {
  resolvePathAnchors(baseLayer, anchors);
  let settings = baseLayer;

  for (const profilePath of profiles ?? []) {
    const profile = resolve(profilePath);
    const layer = await readSettingsFile(profile);
    resolvePathAnchors(layer, anchors, dirname(profile));
    settings = deepMerge(settings, layer, mergeOptions);
  }

  if (overrides) {
    applyOverrides(settings, overrides);
    resolvePathAnchors(settings, anchors, Deno.cwd());
  }

  return settings;
}

export async function loadLayeredConfig<T>(options: LayeredConfigOptions<T>): Promise<T> {
  const anchors = options.pathAnchors ?? {};
  const basePath = resolve(options.basePath);
  const baseLayer = await readSettingsFile(basePath);
  const settings = await mergeConfigLayers(baseLayer, anchors, options.profiles, options.overrides);
  return validateSettings(options.schema, settings);
}

export function defaultSfmToolsDll(repoRoot: string): string {
  return join(
    repoRoot,
    "tools",
    "Sfm.Tools",
    "Sfm.Tools",
    "bin",
    "linux",
    "Release",
    "net10.0",
    "Sfm.Tools.dll",
  );
}

export function defaultSfmToolsLauncher(repoRoot: string): string {
  return join(repoRoot, "tools", "sfm-tools.sh");
}

export async function dumpRepoToolConfig(tool: string, repoRoot: string): Promise<Settings> {
  const launcher = defaultSfmToolsLauncher(repoRoot);
  try {
    await Deno.stat(launcher);
  } catch (error) {
    if (error instanceof Deno.errors.NotFound) {
      throw new Error(`Missing Sfm.Tools launcher at ${launcher}.`);
    }
    throw error;
  }

  const output = await new Deno.Command(launcher, {
    args: ["config", "dump", "--tool", tool, "--format", "json", "--repo-root", repoRoot],
    stdout: "piped",
    stderr: "piped",
  }).output();
  const stdout = new TextDecoder().decode(output.stdout);
  const stderr = new TextDecoder().decode(output.stderr).trim();
  if (!output.success) {
    throw new Error(
      `Failed to load layered config for '${tool}' via Sfm.Tools (exit ${output.code})${stderr ? `: ${stderr}` : ""}`,
    );
  }

  let parsed: unknown;
  try {
    parsed = JSON.parse(stdout);
  } catch (error) {
    throw new Error(`Invalid JSON returned by 'Sfm.Tools config dump --tool ${tool}': ${String(error)}`, {
      cause: error,
    });
  }
  if (!isMapping(parsed)) {
    throw new Error(`Expected JSON mapping from 'Sfm.Tools config dump --tool ${tool}'`);
  }
  return parsed;
}

export async function loadRepoToolConfigWithRoot<T>(
  options: RepoToolConfigOptions<T>,
): Promise<{ repoRoot: string; config: T }> {
  const repoRoot = await findRepoRoot(options.startDirectory ?? Deno.cwd());
  const anchors = typeof options.pathAnchors === "function"
    ? options.pathAnchors(repoRoot)
    : (options.pathAnchors ?? {});

  const baseLayer = await dumpRepoToolConfig(options.tool, repoRoot);
  const settings = await mergeConfigLayers(baseLayer, anchors, options.profiles, options.overrides);

  if (options.section) {
    const sectionValue = settings[options.section];
    if (!isMapping(sectionValue)) {
      throw new Error(`Missing configuration section '${options.section}' for tool '${options.tool}'`);
    }
    return { repoRoot, config: validateSettings(options.schema, sectionValue) };
  }

  return { repoRoot, config: validateSettings(options.schema, settings) };
}

export async function loadRepoToolConfig<T>(options: RepoToolConfigOptions<T>): Promise<T> {
  const { config } = await loadRepoToolConfigWithRoot(options);
  return config;
}

function resolvePathAnchors(
  settings: Settings,
  anchors: Record<string, string>,
  overrideDirectory?: string,
): void {
  for (const [dotPath, baseDirectory] of Object.entries(anchors)) {
    resolvePathAnchorAt(settings, dotPath.split("."), 0, overrideDirectory ?? baseDirectory);
  }
}

function resolvePathAnchorAt(
  cursor: unknown,
  segments: readonly string[],
  index: number,
  baseDirectory: string,
): void {
  const segment = segments[index];
  if (Array.isArray(cursor)) {
    if (segment !== "*") return;
    if (index === segments.length - 1) {
      for (let i = 0; i < cursor.length; i++) {
        const value = cursor[i];
        if (typeof value === "string" && value.trim() !== "") {
          cursor[i] = resolve(baseDirectory, value);
        }
      }
      return;
    }
    for (const child of cursor) {
      resolvePathAnchorAt(child, segments, index + 1, baseDirectory);
    }
    return;
  }

  if (!isMapping(cursor)) return;
  if (index === segments.length - 1) {
    if (segment === "*") {
      for (const [key, value] of Object.entries(cursor)) {
        if (typeof value === "string" && value.trim() !== "") {
          cursor[key] = resolve(baseDirectory, value);
        }
      }
      return;
    }
    const value = cursor[segment];
    if (typeof value === "string" && value.trim() !== "") {
      cursor[segment] = resolve(baseDirectory, value);
    }
    return;
  }

  if (segment === "*") {
    for (const child of Object.values(cursor)) {
      resolvePathAnchorAt(child, segments, index + 1, baseDirectory);
    }
    return;
  }

  resolvePathAnchorAt(cursor[segment], segments, index + 1, baseDirectory);
}

function parsePath(path: string): (string | number)[] {
  const parts: (string | number)[] = [];
  for (const segment of path.split(".")) {
    const match = /^([^.[\]\s]+)?((?:\[\d+\])*)$/.exec(segment);
    if (!segment || !match) throw new Error(`Invalid configuration path '${path}'`);
    const [, key, indices] = match;
    if (key === "__proto__" || key === "constructor" || key === "prototype") {
      throw new Error(`Invalid configuration path '${path}'`);
    }
    if (key !== undefined) parts.push(key);
    if (indices) parts.push(...indices.slice(1, -1).split("][").map(Number));
  }
  if (typeof parts[0] !== "string") throw new Error(`Invalid configuration path '${path}'`);
  return parts;
}

function setValue(current: unknown, parts: (string | number)[], depth: number, value: unknown): unknown {
  const key = parts[depth];
  if (key === undefined) {
    return isMapping(current) && isMapping(value) ? deepMerge(current, value, mergeOptions) : value;
  }
  if (typeof key === "number") {
    const list = Array.isArray(current) ? current : [];
    if (key > list.length) throw new Error(`Configuration index ${key} skips elements in '${parts.join(".")}'`);
    list[key] = setValue(list[key], parts, depth + 1, value);
    return list;
  }
  const mapping = isMapping(current) ? current : {};
  const child = Object.hasOwn(mapping, key) ? mapping[key] : undefined;
  mapping[key] = setValue(child, parts, depth + 1, value);
  return mapping;
}
