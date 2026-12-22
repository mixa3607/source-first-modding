import { extractYaml } from "@std/front-matter";
import { basename, join, resolve } from "@std/path";
import { Liquid } from "liquidjs";
import { z } from "zod";
import { httpUrl } from "../config.ts";
import type { McpConnection } from "../mcp.ts";
import { assertFileExists } from "../paths.ts";

const templateEngine = new Liquid({
  strictVariables: true,
  strictFilters: true,
});

const modelSchema = z.looseObject({
  capabilities: z.looseObject({
    reasoning: z.looseObject({
      supported: z.boolean().optional(),
      effort: z.array(z.string().min(1)).optional(),
    }).optional(),
  }).optional(),
});

export const providerSchema = z.looseObject({
  name: z.string().min(1).optional(),
  env: z.array(z.string().min(1)).optional(),
  package: z.string().min(1),
  settings: z.looseObject({
    baseURL: httpUrl,
    apiKey: z.string().min(1).optional(),
  }),
  models: z.record(z.string().min(1), modelSchema),
});

export const providersMapSchema = z.record(z.string().min(1), providerSchema);

export const openCodeSectionSchema = z.strictObject({
  binary: z.string().trim().min(1),
  tempRoot: z.string().trim().min(1),
  env: z.record(z.string().min(1), z.string()).default({}),
  providers: providersMapSchema.default({}),
});

export type ProviderConfig = z.infer<typeof providerSchema>;
export type ProvidersMap = z.infer<typeof providersMapSchema>;

export interface ModelSelection {
  providerId: string;
  modelId: string;
  variant?: string;
}

export interface AgentDefinition {
  name: string;
  description: string;
  mode: "primary";
  system: string;
}

export interface AgentFiles {
  agent: AgentDefinition;
  prompt: string;
}

export interface OpenCodeAgentConfigEntry {
  description: string;
  mode: "primary";
  steps: number;
  system: string;
  permissions: Array<Record<string, string>>;
}

export interface OpenCodeMcpServerEntry {
  connection: McpConnection;
  timeout: { startup: number; catalog: number; execution: number };
}

export interface BuildOpenCodeConfigOptions {
  defaultAgent: string;
  model: string;
  providers: ProvidersMap;
  mcpServers: Record<string, OpenCodeMcpServerEntry>;
  agents: Record<string, OpenCodeAgentConfigEntry>;
}

export interface SlotPermissionOptions {
  slotDir: string;
  editableRelPath: string;
  editablePath: string;
  readOnlyRoot?: string;
  extraReadPaths?: readonly string[];
  allowWrite?: boolean;
  mcpServerName: string;
}

const agentFrontmatterSchema = z.strictObject({
  description: z.string().trim().min(1),
  mode: z.literal("primary"),
});

export function parseModelRef(model: string): ModelSelection {
  if (model !== model.trim() || /\s/.test(model)) {
    throw new Error(`Model must not contain whitespace, got '${model}'`);
  }
  const hash = model.lastIndexOf("#");
  const base = hash >= 0 ? model.slice(0, hash) : model;
  const variant = hash >= 0 ? model.slice(hash + 1) : undefined;
  const slash = base.indexOf("/");
  if (slash <= 0 || slash === base.length - 1) {
    throw new Error(`Model must use provider/model or provider/model#variant, got '${model}'`);
  }
  if (variant === "") throw new Error(`Model variant is empty in '${model}'`);
  return { providerId: base.slice(0, slash), modelId: base.slice(slash + 1), variant };
}

export function buildSlotPermissions(options: SlotPermissionOptions): Array<Record<string, string>> {
  const extraReads = (options.extraReadPaths ?? []).map((resource) => ({
    action: "read",
    resource,
    effect: "allow",
  }));
  const readOnlyDirRules = options.readOnlyRoot
    ? [{ action: "external_directory", resource: `${options.readOnlyRoot}/*`, effect: "allow" }]
    : [];
  const readOnlyReadRules = options.readOnlyRoot
    ? [{ action: "read", resource: `${options.readOnlyRoot}/*`, effect: "allow" }]
    : [];
  const writeRules = options.allowWrite
    ? [
      { action: "write", resource: options.editableRelPath, effect: "allow" },
      { action: "write", resource: options.editablePath, effect: "allow" },
    ]
    : [];
  return [
    { action: "*", resource: "*", effect: "deny" },
    { action: "external_directory", resource: `${options.slotDir}/*`, effect: "allow" },
    ...readOnlyDirRules,
    { action: "read", resource: options.editableRelPath, effect: "allow" },
    { action: "read", resource: options.editablePath, effect: "allow" },
    ...extraReads,
    ...readOnlyReadRules,
    { action: "edit", resource: options.editableRelPath, effect: "allow" },
    { action: "edit", resource: options.editablePath, effect: "allow" },
    ...writeRules,
    { action: `${options.mcpServerName}_*`, resource: "*", effect: "allow" },
  ];
}

export function buildOpenCodeConfig(options: BuildOpenCodeConfigOptions): Record<string, unknown> {
  const selection = parseModelRef(options.model);
  const provider = validateModelSelection(options.providers, selection);
  const serverNames = Object.keys(options.mcpServers);

  const policies: Array<Record<string, string>> = [
    { action: "mcp.use", resource: "*", effect: "deny" },
    ...serverNames.map((name) => ({ action: "mcp.use", resource: name, effect: "allow" })),
    { action: "skill.use", resource: "*", effect: "deny" },
    { action: "websearch.use", resource: "*", effect: "deny" },
    { action: "plugin.use", resource: "*", effect: "deny" },
    { action: "provider.use", resource: "*", effect: "deny" },
    { action: "provider.use", resource: selection.providerId, effect: "allow" },
  ];

  const mcpServers: Record<string, unknown> = {};
  for (const [name, entry] of Object.entries(options.mcpServers)) {
    mcpServers[name] = {
      type: "remote",
      url: entry.connection.url,
      oauth: false,
      codemode: false,
      headers: { ...entry.connection.headers },
      timeout: { ...entry.timeout },
    };
  }

  return {
    "$schema": "https://opencode.ai/config.json",
    snapshots: false,
    formatter: false,
    default_agent: options.defaultAgent,
    model: options.model,
    policies,
    providers: {
      [selection.providerId]: structuredClone(provider),
    },
    mcp: {
      servers: mcpServers,
    },
    agents: options.agents,
  };
}

export async function loadAgentFiles(directory: string): Promise<AgentFiles> {
  const agentDirectory = await Deno.realPath(resolve(directory));
  const agentPath = join(agentDirectory, "agent.md");
  const promptPath = join(agentDirectory, "prompt.md");
  await Promise.all([assertFileExists(agentPath), assertFileExists(promptPath)]);

  const [agentText, prompt] = await Promise.all([
    Deno.readTextFile(agentPath),
    Deno.readTextFile(promptPath),
  ]);
  const { frontmatter, body } = parseAgentMarkdown(agentText);
  const taskPrompt = prompt.trim();
  if (taskPrompt === "") throw new Error(`${promptPath} must not be empty`);
  return {
    agent: {
      name: basename(agentDirectory),
      description: frontmatter.description,
      mode: frontmatter.mode,
      system: body,
    },
    prompt: taskPrompt,
  };
}

function parseAgentMarkdown(text: string): { frontmatter: z.infer<typeof agentFrontmatterSchema>; body: string } {
  let extracted: { attrs: unknown; body: string };
  try {
    extracted = extractYaml<unknown>(text);
  } catch {
    throw new Error("agent.md must start with YAML frontmatter delimited by ---");
  }
  const parsed = agentFrontmatterSchema.safeParse(extracted.attrs);
  if (!parsed.success) throw new Error(`Invalid agent.md frontmatter:\n${z.prettifyError(parsed.error)}`);
  const body = extracted.body.trim();
  if (body === "") throw new Error("agent.md must contain a system prompt after its frontmatter");
  return { frontmatter: parsed.data, body };
}

export function validateModelSelection(providers: ProvidersMap, selection: ModelSelection): ProviderConfig {
  const provider = providers[selection.providerId];
  if (!provider) {
    const available = Object.keys(providers);
    const suffix = available.length > 0
      ? `Available providers: ${available.join(", ")}`
      : "No providers configured (declare opencode.providers in game.local.yaml)";
    throw new Error(`Provider '${selection.providerId}' is not declared in opencode.providers. ${suffix}`);
  }
  const model = provider.models[selection.modelId];
  if (!model) {
    throw new Error(
      `Model '${selection.modelId}' is not declared for provider '${selection.providerId}' in opencode.providers`,
    );
  }
  if (selection.variant !== undefined) {
    const efforts = model.capabilities?.reasoning?.effort ?? [];
    if (!efforts.includes(selection.variant)) {
      const available = efforts.length > 0 ? efforts.join(", ") : "none";
      throw new Error(
        `Model variant '${selection.variant}' is not supported by '${selection.providerId}/${selection.modelId}' ` +
          `(available: ${available})`,
      );
    }
  }
  credentialEnvNames(provider);
  return provider;
}

export function credentialEnvNames(provider: ProviderConfig): string[] {
  const names = new Set(provider.env ?? []);
  for (const name of collectEnvRefs(provider)) names.add(name);
  if (provider.settings.apiKey !== undefined && !/^\{env:[A-Za-z_][A-Za-z0-9_]*\}$/.test(provider.settings.apiKey)) {
    throw new Error("Provider apiKey must reference an environment variable with {env:NAME}");
  }
  if (JSON.stringify(provider).includes("{file:")) {
    throw new Error("Provider credentials must use explicit environment variables, not {file:...}");
  }
  for (const name of names) {
    if (!/^[A-Za-z_][A-Za-z0-9_]*$/.test(name)) throw new Error(`Invalid environment variable name: '${name}'`);
  }
  if (names.size === 0) {
    throw new Error("Provider must declare credentials through env or an {env:NAME} reference");
  }
  return [...names].sort();
}

export function resolveProviderCredentials(
  provider: ProviderConfig,
  configEnv: Record<string, string>,
  hostEnv: Record<string, string>,
): Record<string, string> {
  const credentials: Record<string, string> = {};
  for (const name of credentialEnvNames(provider)) {
    const value = Object.hasOwn(configEnv, name) ? configEnv[name] : hostEnv[name];
    if (!value) {
      throw new Error(`Required provider credential '${name}' is not set in opencode.env or process environment`);
    }
    credentials[name] = value;
  }
  return credentials;
}

export function collectEnvRefs(value: unknown, names = new Set<string>()): Set<string> {
  if (typeof value === "string") {
    for (const match of value.matchAll(/\{env:([A-Za-z_][A-Za-z0-9_]*)\}/g)) names.add(match[1]);
    return names;
  }
  if (Array.isArray(value)) {
    for (const item of value) collectEnvRefs(item, names);
    return names;
  }
  if (value !== null && typeof value === "object") {
    for (const item of Object.values(value)) collectEnvRefs(item, names);
  }
  return names;
}

export function renderTemplate(template: string, values: Record<string, unknown>): string {
  return templateEngine.parseAndRenderSync(template, values);
}

export function redactSecrets(text: string, secrets: Iterable<string>): string {
  let redacted = text;
  for (const secret of secrets) {
    if (secret.length >= 6) redacted = redacted.replaceAll(secret, "[REDACTED]");
  }
  return redacted;
}

export async function assertOpenCodeBinary(opencodePath: string): Promise<void> {
  try {
    await assertFileExists(opencodePath);
  } catch (error) {
    throw new Error(
      `OpenCode binary not found at '${opencodePath}'. Install it with ./vendor/opencode/fetch.sh (${String(error)})`,
      { cause: error },
    );
  }
}
