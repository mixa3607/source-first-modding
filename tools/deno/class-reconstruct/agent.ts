import { dirname, resolve } from "@std/path";
import type { GameIdentity } from "../lib/config.ts";
import {
  type AgentDefinition,
  buildOpenCodeConfig,
  type McpConnection,
  type ProvidersMap,
  renderTemplate,
} from "../lib/opencode.ts";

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

  return buildOpenCodeConfig({
    defaultAgent: agentName,
    model: options.model,
    providers: options.providers,
    mcpServers: {
      reconstruct: {
        connection: options.connection,
        timeout: { startup: 60_000, catalog: 60_000, execution: 900_000 },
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
  });
}
