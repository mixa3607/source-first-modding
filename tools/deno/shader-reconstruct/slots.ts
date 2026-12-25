import { join } from "@std/path";
import { Semaphore } from "../lib/concurrency.ts";
import type { OpenCodeBatchWorkspace } from "../lib/opencode/batch.ts";
import {
  type AgentFiles,
  buildOpenCodeConfig,
  buildSlotPermissions,
  type OpenCodeAgentConfigEntry,
  type OpenCodeMcpServerEntry,
} from "../lib/opencode/config.ts";
import { removeIfExists } from "../lib/paths.ts";
import type { ReconstructKind, ShaderReconstructConfig } from "./config.ts";
import type { ActiveShaderTask, ShaderSlotHandle } from "./mcp_server.ts";
import type { PreparedBundle } from "./types.ts";

export interface ReusableSlot {
  index: number;
  kind: ReconstructKind;
  agentName: string;
  mcpName: string;
  slotDir: string;
  runtimeDir: string;
  compiledDir: string;
  contextPath: string;
  candidateRelPath: string;
  candidatePath: string;
  handle: ShaderSlotHandle;
}

export async function createReusableSlots(
  workspace: OpenCodeBatchWorkspace,
  kind: ReconstructKind = "shader",
): Promise<{
  slots: ReusableSlot[];
  mcpEntries: Map<string, ShaderSlotHandle>;
  mcpTokens: Map<string, string>;
}> {
  const mcpEntries = new Map<string, ShaderSlotHandle>();
  const mcpTokens = new Map<string, string>();
  const slots: ReusableSlot[] = [];
  const candidateRelPath = kind === "compute" ? "candidate.compute" : "candidate.shader";

  for (const wsSlot of workspace.slots) {
    const agentName = kind === "compute" ? `compute-${wsSlot.index}` : `shader-${wsSlot.index}`;
    const mcpName = kind === "compute" ? `computecheck_${wsSlot.index}` : `shadercheck_${wsSlot.index}`;
    const compiledDir = join(wsSlot.slotDir, "compiled");
    await Deno.mkdir(compiledDir, { recursive: true });

    const contextPath = join(wsSlot.slotDir, "context.md");
    const candidatePath = join(wsSlot.slotDir, candidateRelPath);
    const token = `Bearer ${crypto.randomUUID()}`;
    const handle: ShaderSlotHandle = { current: null, mutex: new Semaphore(1) };

    mcpEntries.set(token, handle);
    mcpTokens.set(mcpName, token);
    slots.push({
      index: wsSlot.index,
      kind,
      agentName,
      mcpName,
      slotDir: wsSlot.slotDir,
      runtimeDir: wsSlot.clientRuntimeDir,
      compiledDir,
      contextPath,
      candidateRelPath,
      candidatePath,
      handle,
    });
  }

  return { slots, mcpEntries, mcpTokens };
}

export function bindSlotToBundle(options: {
  slot: ReusableSlot;
  bundle: PreparedBundle;
  batchDir: string;
  extractedDir: string;
}): Promise<ActiveShaderTask> {
  const { slot, bundle, batchDir, extractedDir } = options;
  return slot.handle.mutex.run(async () => {
    await removeIfExists(slot.compiledDir, { recursive: true });
    await Deno.mkdir(slot.compiledDir, { recursive: true });
    await Deno.writeTextFile(slot.contextPath, bundle.contextMarkdown);
    await Deno.writeTextFile(slot.candidatePath, bundle.scaffoldText);

    const task: ActiveShaderTask = {
      kind: bundle.kind,
      shaderName: bundle.shaderName,
      slug: bundle.slug,
      contractPath: join(batchDir, "work", bundle.slug, "contract.json"),
      candidatePath: slot.candidatePath,
      extractedShaderDir: join(extractedDir, bundle.slug),
      compiledDir: slot.compiledDir,
      notesPath: join(batchDir, "notes.jsonl"),
      origHlslByKey: bundle.origHlslByKey,
      kernelIndexByName: bundle.kind === "compute" ? bundle.kernelIndexByName : undefined,
      checkCalls: 0,
      inspectCalls: 0,
      includeReads: 0,
      notesCount: 0,
      lastResult: null,
      lastComputeResult: null,
    };
    slot.handle.current = task;
    return task;
  });
}

export function unbindSlot(slot: ReusableSlot): Promise<void> {
  return slot.handle.mutex.run(() => {
    slot.handle.current = null;
    return Promise.resolve();
  });
}

export function buildBatchOpenCodeConfig(options: {
  config: ShaderReconstructConfig;
  agentFiles: AgentFiles;
  slots: ReusableSlot[];
  mcpUrl: string;
  mcpTokens: ReadonlyMap<string, string>;
}): Record<string, unknown> {
  const mcpServers: Record<string, OpenCodeMcpServerEntry> = {};
  const agents: Record<string, OpenCodeAgentConfigEntry> = {};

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
      permissions: buildSlotPermissions({
        slotDir: slot.slotDir,
        editableRelPath: slot.candidateRelPath,
        editablePath: slot.candidatePath,
        extraReadPaths: ["context.md", slot.contextPath],
        allowWrite: true,
        mcpServerName: slot.mcpName,
      }),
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
