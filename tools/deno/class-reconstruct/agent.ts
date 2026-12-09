import { dirname, resolve } from "@std/path";
import {
  type AgentDefinition,
  type AgentFiles,
  collectEnvRefs,
  credentialEnvNames,
  type GameIdentity,
  loadAgentFiles,
  type McpConnection,
  type ProviderConfig,
  type ProvidersMap,
  redactSecrets,
  renderTemplate,
  resolveProviderCredentials,
  validateModelSelection,
} from "../lib/opencode.ts";
import { parseModelRef } from "../lib/reconstruction.ts";

export {
  type AgentDefinition,
  type AgentFiles,
  collectEnvRefs,
  credentialEnvNames,
  type GameIdentity,
  loadAgentFiles,
  type McpConnection,
  type ProviderConfig,
  type ProvidersMap,
  redactSecrets,
  renderTemplate,
  resolveProviderCredentials,
  validateModelSelection,
};

export interface WorkerConfigOptions {
  agent: AgentDefinition;
  game: GameIdentity;
  assembly: string;
  providers: ProvidersMap;
  model: string;
  steps: number;
  connection: McpConnection;
  candidatePath: string;
  referenceRoot: string;
}

export function buildWorkerConfig(options: WorkerConfigOptions): Record<string, unknown> {
  const selection = parseModelRef(options.model);
  const provider = validateModelSelection(options.providers, selection);
  const authorization = options.connection.headers.Authorization;
  if (!authorization) throw new Error("Reconstruction connection is missing its Authorization header");

  const candidate = resolve(options.candidatePath);
  const workDirectory = dirname(candidate);
  const referenceRoot = resolve(options.referenceRoot);
  const agentName = options.agent.name;
  const system = renderTemplate(options.agent.system, {
    steps: String(options.steps),
    gameName: options.game.name,
    gameVersion: options.game.version,
    unityVersion: options.game.unityVersion,
    assembly: options.assembly,
  });

  return {
    "$schema": "https://opencode.ai/config.json",
    snapshots: false,
    formatter: false,
    default_agent: agentName,
    model: options.model,
    policies: [
      { action: "mcp.use", resource: "*", effect: "deny" },
      { action: "mcp.use", resource: "reconstruct", effect: "allow" },
      { action: "skill.use", resource: "*", effect: "deny" },
      { action: "websearch.use", resource: "*", effect: "deny" },
      { action: "plugin.use", resource: "*", effect: "deny" },
      { action: "provider.use", resource: "*", effect: "deny" },
      { action: "provider.use", resource: selection.providerId, effect: "allow" },
    ],
    providers: {
      [selection.providerId]: structuredClone(provider),
    },
    mcp: {
      servers: {
        reconstruct: {
          type: "remote",
          url: options.connection.url,
          oauth: false,
          codemode: false,
          headers: { ...options.connection.headers },
          timeout: { startup: 60_000, catalog: 60_000, execution: 900_000 },
        },
      },
    },
    agents: {
      [agentName]: {
        description: options.agent.description,
        mode: options.agent.mode,
        steps: options.steps,
        system,
        permissions: [
          { action: "*", resource: "*", effect: "deny" },
          { action: "external_directory", resource: `${workDirectory}/*`, effect: "allow" },
          { action: "external_directory", resource: `${referenceRoot}/*`, effect: "allow" },
          { action: "read", resource: "Candidate.cs", effect: "allow" },
          { action: "read", resource: candidate, effect: "allow" },
          { action: "read", resource: `${referenceRoot}/*`, effect: "allow" },
          { action: "edit", resource: "Candidate.cs", effect: "allow" },
          { action: "edit", resource: candidate, effect: "allow" },
          { action: "reconstruct_*", resource: "*", effect: "allow" },
        ],
      },
    },
  };
}
