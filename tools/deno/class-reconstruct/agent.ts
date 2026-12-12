import { dirname, resolve } from "@std/path";
import type { GameIdentity } from "../lib/config.ts";
import {
  type AgentDefinition,
  buildOpenCodeConfig,
  type McpConnection,
  type OpenCodeAgentConfigEntry,
  type OpenCodeMcpServerEntry,
  type ProvidersMap,
  renderTemplate,
} from "../lib/opencode.ts";

export interface ReconstructSlotConfigSpec {
  index: number;
  mcpServerName: string;
  candidateRelPath: string;
  candidatePath: string;
  connection: McpConnection;
}

export interface ReconstructServerConfigOptions {
  agent: AgentDefinition;
  game: GameIdentity;
  assembly: string;
  providers: ProvidersMap;
  model: string;
  stepBudgets: readonly number[];
  referenceRoot: string;
  slots: readonly ReconstructSlotConfigSpec[];
}

export function reconstructSlotAgentName(
  baseAgentName: string,
  slotIndex: number,
  steps: number,
  singleBudget: boolean,
): string {
  return singleBudget ? `${baseAgentName}-${slotIndex}` : `${baseAgentName}-${slotIndex}-s${steps}`;
}

export function buildReconstructServerConfig(options: ReconstructServerConfigOptions): Record<string, unknown> {
  if (options.slots.length === 0) throw new Error("At least one reconstruction slot is required");
  const distinctBudgets = [...new Set(options.stepBudgets)].sort((a, b) => a - b);
  if (distinctBudgets.length === 0) throw new Error("At least one step budget is required");

  const referenceRoot = resolve(options.referenceRoot);
  const singleBudget = distinctBudgets.length === 1;

  const mcpServers: Record<string, OpenCodeMcpServerEntry> = {};
  const agents: Record<string, OpenCodeAgentConfigEntry> = {};
  let defaultAgent = "";

  for (const slot of options.slots) {
    if (!slot.connection.headers.Authorization) {
      throw new Error(`Reconstruction slot ${slot.index} connection is missing its Authorization header`);
    }
    const candidatePath = resolve(slot.candidatePath);
    const slotDir = dirname(candidatePath);

    mcpServers[slot.mcpServerName] = {
      connection: slot.connection,
      timeout: { startup: 60_000, catalog: 60_000, execution: 900_000 },
    };

    const permissions: Array<Record<string, string>> = [
      { action: "*", resource: "*", effect: "deny" },
      { action: "external_directory", resource: `${slotDir}/*`, effect: "allow" },
      { action: "external_directory", resource: `${referenceRoot}/*`, effect: "allow" },
      { action: "read", resource: slot.candidateRelPath, effect: "allow" },
      { action: "read", resource: candidatePath, effect: "allow" },
      { action: "read", resource: `${referenceRoot}/*`, effect: "allow" },
      { action: "edit", resource: slot.candidateRelPath, effect: "allow" },
      { action: "edit", resource: candidatePath, effect: "allow" },
      { action: `${slot.mcpServerName}_*`, resource: "*", effect: "allow" },
    ];

    for (const steps of distinctBudgets) {
      const agentName = reconstructSlotAgentName(options.agent.name, slot.index, steps, singleBudget);
      if (!defaultAgent) defaultAgent = agentName;
      const system = renderTemplate(options.agent.system, {
        steps: String(steps),
        candidateFile: slot.candidateRelPath,
        mcpPrefix: slot.mcpServerName,
        gameName: options.game.name,
        gameVersion: options.game.version,
        unityVersion: options.game.unityVersion,
        assembly: options.assembly,
      });

      agents[agentName] = {
        description: options.agent.description,
        mode: options.agent.mode,
        steps,
        system,
        permissions: permissions.map((entry) => ({ ...entry })),
      };
    }
  }

  return buildOpenCodeConfig({
    defaultAgent,
    model: options.model,
    providers: options.providers,
    mcpServers,
    agents,
  });
}
