import { join } from "@std/path";
import { Semaphore } from "../lib/concurrency.ts";
import type { OpenCodeBatchWorkspace } from "../lib/opencode/batch.ts";
import { type AgentFiles, buildOpenCodeConfig } from "../lib/opencode/config.ts";
import { removeIfExists } from "../lib/paths.ts";
import type { ShaderReconstructConfig } from "./config.ts";
import type { ActiveShaderTask, ShaderSlotHandle } from "./mcp_server.ts";
import type { PreparedShaderBundle } from "./types.ts";

export interface ReusableSlot {
  index: number;
  agentName: string;
  mcpName: string;
  slotDir: string;
  runtimeDir: string;
  compiledDir: string;
  contextPath: string;
  candidatePath: string;
  handle: ShaderSlotHandle;
}

function toAnnotatedHlslPath(dxbcPath: string): string {
  return dxbcPath.toLowerCase().endsWith(".dxbc")
    ? `${dxbcPath.slice(0, -".dxbc".length)}.annotated.hlsl`
    : `${dxbcPath}.annotated.hlsl`;
}

function buildOrigHlslLookup(bundle: PreparedShaderBundle): Map<string, string> {
  const map = new Map<string, string>();
  for (const pass of bundle.contract.passes) {
    if (pass.type !== "Normal" || typeof pass.index !== "number" || !Array.isArray(pass.variants)) {
      continue;
    }
    for (const v of pass.variants as Array<Record<string, unknown>>) {
      if (typeof v.tag !== "string") continue;
      if (typeof v.vsDxbc === "string") {
        map.set(`${pass.index}:vs:${v.tag}`, toAnnotatedHlslPath(v.vsDxbc));
      }
      if (typeof v.psDxbc === "string") {
        map.set(`${pass.index}:ps:${v.tag}`, toAnnotatedHlslPath(v.psDxbc));
      }
    }
  }
  return map;
}

export async function createReusableSlots(workspace: OpenCodeBatchWorkspace): Promise<{
  slots: ReusableSlot[];
  mcpEntries: Map<string, ShaderSlotHandle>;
  mcpTokens: Map<string, string>;
}> {
  const mcpEntries = new Map<string, ShaderSlotHandle>();
  const mcpTokens = new Map<string, string>();
  const slots: ReusableSlot[] = [];

  for (const wsSlot of workspace.slots) {
    const agentName = `shader-${wsSlot.index}`;
    const mcpName = `shadercheck_${wsSlot.index}`;
    const compiledDir = join(wsSlot.slotDir, "compiled");
    await Deno.mkdir(compiledDir, { recursive: true });

    const contextPath = join(wsSlot.slotDir, "context.md");
    const candidatePath = join(wsSlot.slotDir, "candidate.shader");
    const token = `Bearer ${crypto.randomUUID()}`;
    const handle: ShaderSlotHandle = { current: null, mutex: new Semaphore(1) };

    mcpEntries.set(token, handle);
    mcpTokens.set(mcpName, token);
    slots.push({
      index: wsSlot.index,
      agentName,
      mcpName,
      slotDir: wsSlot.slotDir,
      runtimeDir: wsSlot.clientRuntimeDir,
      compiledDir,
      contextPath,
      candidatePath,
      handle,
    });
  }

  return { slots, mcpEntries, mcpTokens };
}

export async function bindSlotToBundle(options: {
  slot: ReusableSlot;
  bundle: PreparedShaderBundle;
  batchDir: string;
  extractedDir: string;
}): Promise<ActiveShaderTask> {
  const { slot, bundle, batchDir, extractedDir } = options;
  await removeIfExists(slot.compiledDir, { recursive: true });
  await Deno.mkdir(slot.compiledDir, { recursive: true });
  await Deno.writeTextFile(slot.contextPath, bundle.contextMarkdown);
  await Deno.writeTextFile(slot.candidatePath, bundle.scaffoldText);

  const task: ActiveShaderTask = {
    shaderName: bundle.shaderName,
    slug: bundle.slug,
    contractPath: join(batchDir, "work", bundle.slug, "contract.json"),
    candidatePath: slot.candidatePath,
    extractedShaderDir: join(extractedDir, bundle.slug),
    compiledDir: slot.compiledDir,
    notesPath: join(batchDir, "notes.jsonl"),
    origHlslByKey: buildOrigHlslLookup(bundle),
    checkCalls: 0,
    inspectCalls: 0,
    includeReads: 0,
    notesCount: 0,
    lastResult: null,
  };
  slot.handle.current = task;
  return task;
}

export function buildBatchOpenCodeConfig(options: {
  config: ShaderReconstructConfig;
  agentFiles: AgentFiles;
  slots: ReusableSlot[];
  mcpUrl: string;
  mcpTokens: ReadonlyMap<string, string>;
}): Record<string, unknown> {
  const mcpServers: Record<string, {
    connection: { url: string; headers: Record<string, string> };
    timeout: { startup: number; catalog: number; execution: number };
  }> = {};
  const agents: Record<string, {
    description: string;
    mode: "primary";
    steps: number;
    system: string;
    permissions: Array<Record<string, string>>;
  }> = {};

  for (const slot of options.slots) {
    mcpServers[slot.mcpName] = {
      connection: { url: options.mcpUrl, headers: { Authorization: options.mcpTokens.get(slot.mcpName)! } },
      timeout: { startup: 15_000, catalog: 15_000, execution: (options.config.checkTimeoutSeconds + 15) * 1000 },
    };
    agents[slot.agentName] = {
      description: options.agentFiles.agent.description,
      mode: "primary",
      steps: options.config.steps,
      system: options.agentFiles.agent.system,
      permissions: [
        { action: "*", resource: "*", effect: "deny" },
        { action: "external_directory", resource: `${slot.slotDir}/*`, effect: "allow" },
        { action: "read", resource: "context.md", effect: "allow" },
        { action: "read", resource: slot.contextPath, effect: "allow" },
        { action: "read", resource: "candidate.shader", effect: "allow" },
        { action: "read", resource: slot.candidatePath, effect: "allow" },
        { action: "edit", resource: "candidate.shader", effect: "allow" },
        { action: "edit", resource: slot.candidatePath, effect: "allow" },
        { action: "write", resource: "candidate.shader", effect: "allow" },
        { action: "write", resource: slot.candidatePath, effect: "allow" },
        { action: `${slot.mcpName}_*`, resource: "*", effect: "allow" },
      ],
    };
  }

  return buildOpenCodeConfig({
    defaultAgent: options.slots[0].agentName,
    model: options.config.model,
    providers: options.config.providers,
    mcpServers,
    agents,
  });
}
