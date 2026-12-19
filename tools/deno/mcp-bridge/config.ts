import { z } from "zod";
import { httpUrl, loadRepoToolConfig, type Override } from "../lib/config.ts";
import { findRepoRoot } from "../lib/paths.ts";

const directory = import.meta.dirname!;

const timeoutsSchema = z.strictObject({
  connectMs: z.number().int().positive(),
  listMs: z.number().int().positive(),
  callMs: z.number().int().positive(),
});

const instanceSchema = z.strictObject({
  upstreamUrl: httpUrl,
  cachePath: z.string().trim().min(1),
  compileEvalTool: z.string().trim().min(1).optional(),
  timeouts: timeoutsSchema.partial().optional(),
});

const sectionSchema = z.strictObject({
  instance: z.string().trim().min(1).nullable(),
  timeouts: timeoutsSchema,
  instances: z.record(z.string().min(1), instanceSchema),
});

export interface BridgeConfig {
  repoRoot: string;
  instance: string;
  upstreamUrl: string;
  cachePath: string;
  compileEvalTool?: string;
  timeouts: z.infer<typeof timeoutsSchema>;
}

export async function loadConfig(profiles: string[] = [], overrides: Override[] = []): Promise<BridgeConfig> {
  const repoRoot = await findRepoRoot(directory);
  const section = await loadRepoToolConfig({
    tool: "mcp-bridge",
    section: "mcpBridge",
    startDirectory: directory,
    profiles,
    overrides,
    schema: sectionSchema,
    pathAnchors: (root) => ({
      "mcpBridge.instances.*.cachePath": root,
    }),
  });

  const available = Object.keys(section.instances).sort();
  if (!section.instance) {
    const hint = available.length > 0 ? ` Available instances: ${available.join(", ")}.` : "";
    throw new Error(`Missing 'mcpBridge.instance'. Pass --set mcpBridge.instance=<name>.${hint}`);
  }

  const selected = section.instances[section.instance];
  if (!selected) {
    const hint = available.length > 0 ? ` Available instances: ${available.join(", ")}.` : " No instances configured.";
    throw new Error(`Unknown mcpBridge instance '${section.instance}'.${hint}`);
  }

  return {
    repoRoot,
    instance: section.instance,
    upstreamUrl: selected.upstreamUrl,
    cachePath: selected.cachePath,
    compileEvalTool: selected.compileEvalTool,
    timeouts: {
      ...section.timeouts,
      ...selected.timeouts,
    },
  };
}
