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
      permissions: [
        { action: "*", resource: "*", effect: "deny" },
        { action: "external_directory", resource: `${slotDir}/*`, effect: "allow" },
        { action: "external_directory", resource: `${assemblyRoot}/*`, effect: "allow" },
        { action: "read", resource: slot.planRelPath, effect: "allow" },
        { action: "read", resource: planPath, effect: "allow" },
        { action: "read", resource: `${assemblyRoot}/*`, effect: "allow" },
        { action: "edit", resource: slot.planRelPath, effect: "allow" },
        { action: "edit", resource: planPath, effect: "allow" },
        { action: `${slot.mcpServerName}_*`, resource: "*", effect: "allow" },
      ],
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
