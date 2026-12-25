import { dirname, resolve } from "@std/path";
import type { GameIdentity } from "../lib/config.ts";
import type { McpConnection } from "../lib/mcp.ts";
import {
  type AgentDefinition,
  buildOpenCodeConfig,
  buildSlotPermissions,
  type OpenCodeAgentConfigEntry,
  type OpenCodeMcpServerEntry,
  type ProvidersMap,
  renderTemplate,
} from "../lib/opencode/config.ts";
import type { InspectResult } from "./sfm_polish.ts";

export interface PolishSlotConfigSpec {
  index: number;
  agentName: string;
  mcpServerName: string;
  verifyToolName: string;
  planRelPath: string;
  planPath: string;
  connection: McpConnection;
}

export interface PolishServerConfigOptions {
  agent: AgentDefinition;
  game: GameIdentity;
  assembly: string;
  providers: ProvidersMap;
  model: string;
  steps: number;
  assemblyRoot: string;
  slots: readonly PolishSlotConfigSpec[];
}

export function buildPolishServerConfig(options: PolishServerConfigOptions): Record<string, unknown> {
  if (options.slots.length === 0) throw new Error("At least one polish slot is required");
  const assemblyRoot = resolve(options.assemblyRoot);

  const mcpServers: Record<string, OpenCodeMcpServerEntry> = {};
  const agents: Record<string, OpenCodeAgentConfigEntry> = {};

  for (const slot of options.slots) {
    const planPath = resolve(slot.planPath);
    const slotDir = dirname(planPath);
    const system = renderTemplate(options.agent.system, {
      steps: String(options.steps),
      planFile: slot.planRelPath,
      verifyTool: slot.verifyToolName,
      gameName: options.game.name,
      gameVersion: options.game.version,
      unityVersion: options.game.unityVersion,
      assembly: options.assembly,
    });

    mcpServers[slot.mcpServerName] = {
      connection: slot.connection,
      timeout: { startup: 30_000, catalog: 30_000, execution: 180_000 },
    };

    agents[slot.agentName] = {
      description: options.agent.description,
      mode: options.agent.mode,
      steps: options.steps,
      system,
      permissions: buildSlotPermissions({
        slotDir,
        editableRelPath: slot.planRelPath,
        editablePath: planPath,
        readOnlyRoot: assemblyRoot,
        mcpServerName: slot.mcpServerName,
      }),
    };
  }

  return buildOpenCodeConfig({
    defaultAgent: options.slots[0].agentName,
    model: options.model,
    providers: options.providers,
    mcpServers,
    agents,
  });
}

export function renderPolishPrompt(
  template: string,
  relativePath: string,
  targetPath: string,
  inspect: InspectResult,
  slot: { planFile: string; verifyTool: string } = { planFile: "plan.json", verifyTool: "polish_0_verify_plan" },
): string {
  return renderTemplate(template, {
    relativePath,
    targetFile: targetPath,
    types: inspect.types.join(", "),
    planFile: slot.planFile,
    verifyTool: slot.verifyTool,
    uninformativeCount: String(inspect.uninformativeCount),
    symbolTable: formatSymbolTable(inspect),
    neighborList: formatNeighborList(inspect),
    incomingNeighborList: formatIncomingNeighborList(inspect),
  });
}

export function formatSymbolTable(inspect: InspectResult): string {
  const candidates = inspect.symbols.filter((s) => s.isUninformative);
  if (candidates.length === 0) {
    return "(none — no uninformative locals/parameters; add high-signal <summary> comments or leave an empty plan if self-explanatory)";
  }
  const lines = [
    "| line | type | method | parameterTypes | kind | old | symbolType | renameAllowed |",
    "| ---: | --- | --- | --- | --- | --- | --- | --- |",
  ];
  for (const s of candidates) {
    const params = JSON.stringify(s.parameterTypes);
    const allowed = s.renameAllowed ? "true" : `false (${s.disallowReason ?? "blocked"})`;
    lines.push(
      `| ${s.line} | ${s.type} | ${s.method} | ${params} | ${s.kind} | \`${s.name}\` | \`${s.symbolType}\` | ${allowed} |`,
    );
  }
  return lines.join("\n");
}

export function formatNeighborList(inspect: InspectResult): string {
  if (inspect.neighbors.length === 0) return "(none)";
  return inspect.neighbors.map((n) => `- \`${n.fullType}\` → \`${n.absolutePath}\``).join("\n");
}

export function formatIncomingNeighborList(inspect: InspectResult): string {
  if (inspect.incomingNeighbors.length === 0) return "(none)";
  return inspect.incomingNeighbors
    .map((n) =>
      `- \`${n.fullType}\` (${n.referenceCount} ref${n.referenceCount === 1 ? "" : "s"}) → \`${n.absolutePath}\``
    )
    .join("\n");
}
