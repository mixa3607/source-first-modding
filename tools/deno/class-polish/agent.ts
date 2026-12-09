import { dirname, resolve } from "@std/path";
import {
  type AgentDefinition,
  type GameIdentity,
  type McpConnection,
  type ProvidersMap,
  renderTemplate,
  validateModelSelection,
} from "../lib/opencode.ts";
import { parseModelRef } from "../lib/reconstruction.ts";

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
  const selection = parseModelRef(options.model);
  const provider = validateModelSelection(options.providers, selection);
  const assemblyRoot = resolve(options.assemblyRoot);

  const policies: Array<Record<string, string>> = [
    { action: "mcp.use", resource: "*", effect: "deny" },
    ...options.slots.map((slot) => ({ action: "mcp.use", resource: slot.mcpServerName, effect: "allow" })),
    { action: "skill.use", resource: "*", effect: "deny" },
    { action: "websearch.use", resource: "*", effect: "deny" },
    { action: "plugin.use", resource: "*", effect: "deny" },
    { action: "provider.use", resource: "*", effect: "deny" },
    { action: "provider.use", resource: selection.providerId, effect: "allow" },
  ];

  const mcpServers: Record<string, unknown> = {};
  const agents: Record<string, unknown> = {};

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
      type: "remote",
      url: slot.connection.url,
      oauth: false,
      codemode: false,
      headers: { ...slot.connection.headers },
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

  return {
    "$schema": "https://opencode.ai/config.json",
    snapshots: false,
    formatter: false,
    default_agent: options.slots[0].agentName,
    model: options.model,
    policies,
    providers: {
      [selection.providerId]: structuredClone(provider),
    },
    mcp: {
      servers: mcpServers,
    },
    agents,
  };
}
