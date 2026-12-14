import { extractYaml } from "@std/front-matter";
import { basename, join, resolve } from "@std/path";
import { toText } from "@std/streams";
import { z } from "zod";
import { type GameIdentity, gameIdentitySchema, httpUrl } from "./config.ts";
import { assertFileExists } from "./paths.ts";
import { type ModelSelection, parseModelRef } from "./reconstruction.ts";

export { type GameIdentity, gameIdentitySchema };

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
export type OpenCodeSection = z.infer<typeof openCodeSectionSchema>;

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

export interface McpConnection {
  url: string;
  headers: Record<string, string>;
}

export interface WorkerMetrics {
  steps: number;
  toolCalls: number;
  tokens: {
    input: number;
    output: number;
    reasoning: number;
    cacheRead: number;
  };
  cost: number;
  errors: string[];
}

export interface OpenCodeServerConnection {
  url: string;
  password: string;
}

export interface OpenCodeServerOptions {
  opencode: string;
  workDir: string;
  runtimeDir: string;
  config: Record<string, unknown>;
  credentials: Record<string, string>;
  hostEnv: Record<string, string>;
  secrets: Iterable<string>;
  startupTimeoutMs?: number;
  signal?: AbortSignal;
  onUnexpectedExit?: (code: number, logs: string) => void;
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

const agentFrontmatterSchema = z.strictObject({
  description: z.string().trim().min(1),
  mode: z.literal("primary"),
});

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

export interface OpenCodeServerHandle extends OpenCodeServerConnection {
  close: () => Promise<void>;
  [Symbol.asyncDispose]: () => Promise<void>;
}

export interface WorkerRunOptions {
  opencode: string;
  agentName: string;
  model: string;
  workDir: string;
  runtimeDir: string;
  server: OpenCodeServerConnection;
  prompt: string;
  title: string;
  timeoutMs: number;
  maxRetryWaitMs?: number;
  hostEnv: Record<string, string>;
  secrets: Iterable<string>;
  signal?: AbortSignal;
  onFatalProviderError?: (reason: string) => void;
}

export interface WorkerOutcome {
  started: boolean;
  exitCode: number | null;
  timedOut: boolean;
  aborted: boolean;
  fatalProviderError?: string;
  stdout: string;
  stderr: string;
  error?: string;
  metrics: WorkerMetrics;
}

const proxyEnvironment = [
  "HTTP_PROXY",
  "HTTPS_PROXY",
  "NO_PROXY",
  "ALL_PROXY",
  "SSL_CERT_FILE",
  "SSL_CERT_DIR",
  "NODE_EXTRA_CA_CERTS",
];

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
      throw new Error(`Required provider credential '${name}' is not set in config.env or process environment`);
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

export function renderTemplate(template: string, values: Record<string, string>): string {
  return template.replaceAll(
    /\{\{([A-Za-z][A-Za-z0-9]*)\}\}/g,
    (placeholder, name: string) => values[name] ?? placeholder,
  );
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

export function makeBatchId(startedAt = new Date().toISOString()): string {
  return `${startedAt.replaceAll(":", "-").replaceAll(".", "-")}-${crypto.randomUUID().slice(0, 8)}`;
}

export async function prepareOpenCodeBatch(options: {
  opencode: string;
  model: string;
  providers: ProvidersMap;
  env: Record<string, string>;
  hostEnv: Record<string, string>;
}): Promise<{
  provider: ProviderConfig;
  credentials: Record<string, string>;
  secrets: string[];
}> {
  const selection = parseModelRef(options.model);
  const provider = validateModelSelection(options.providers, selection);
  const credentials = resolveProviderCredentials(provider, options.env, options.hostEnv);
  await assertOpenCodeBinary(options.opencode);
  return { provider, credentials, secrets: Object.values(credentials) };
}

export async function startOpenCodeServer(options: OpenCodeServerOptions): Promise<OpenCodeServerHandle> {
  const password = crypto.randomUUID();
  const secrets = [...options.secrets, password];
  if (options.signal?.aborted) {
    throw new Error("OpenCode server start was aborted");
  }

  const configDir = join(options.runtimeDir, "config", "opencode");
  await Deno.mkdir(configDir, { recursive: true });
  const configFile = join(configDir, "opencode.json");
  await Deno.writeTextFile(configFile, JSON.stringify(options.config, null, 2) + "\n", { mode: 0o600 });

  const environment = await buildServerEnvironment({
    workDir: options.workDir,
    runtimeDir: options.runtimeDir,
    credentials: options.credentials,
    hostEnv: options.hostEnv,
  });
  environment.OPENCODE_SERVER_PASSWORD = password;

  const command = new Deno.Command(options.opencode, {
    args: ["serve", "--hostname", "127.0.0.1", "--port", "0"],
    cwd: options.workDir,
    env: environment,
    clearEnv: true,
    stdin: "null",
    stdout: "piped",
    stderr: "piped",
  });

  let child: Deno.ChildProcess;
  try {
    child = command.spawn();
  } catch (error) {
    throw new Error(`Failed to start OpenCode server: ${redactSecrets(String(error), secrets)}`);
  }

  let closed = false;
  let started = false;
  const killer = createProcessTerminator(child);

  let resolveUrl!: (url: string) => void;
  let rejectUrl!: (error: Error) => void;
  const urlPromise = new Promise<string>((res, rej) => {
    resolveUrl = res;
    rejectUrl = rej;
  });

  const recentLogs: string[] = [];
  const handleLine = (line: string) => {
    recentLogs.push(line);
    if (recentLogs.length > 40) recentLogs.shift();
    const match = /server listening on (http:\/\/127\.0\.0\.1:\d+)/.exec(line);
    if (match) {
      started = true;
      resolveUrl(match[1]);
    }
  };

  const stdoutDrain = drainLines(child.stdout, handleLine);
  const stderrDrain = drainLines(child.stderr, handleLine);
  const statusPromise = child.status.then((status) => {
    const logs = redactSecrets(recentLogs.join("\n"), secrets);
    if (!started) {
      rejectUrl(new Error(`OpenCode server exited prematurely with status ${status.code}: ${logs}`));
    } else if (!closed) {
      options.onUnexpectedExit?.(status.code, logs);
    }
    return status;
  });

  const startupTimeoutMs = options.startupTimeoutMs ?? 30_000;
  const startupTimer = setTimeout(() => {
    rejectUrl(
      new Error(
        `Timed out waiting for OpenCode server after ${formatTimeout(startupTimeoutMs)}: ${
          redactSecrets(recentLogs.join("\n"), secrets)
        }`,
      ),
    );
  }, startupTimeoutMs);

  const onAbort = () => {
    rejectUrl(new Error("OpenCode server start was aborted"));
    killer.stop();
  };
  options.signal?.addEventListener("abort", onAbort, { once: true });

  async function close(): Promise<void> {
    if (closed) return;
    closed = true;
    options.signal?.removeEventListener("abort", onAbort);
    killer.stop();
    await Promise.allSettled([statusPromise, stdoutDrain, stderrDrain]);
    killer.clear();
  }

  let url: string;
  try {
    url = await urlPromise;
  } catch (error) {
    await close();
    throw error;
  } finally {
    clearTimeout(startupTimer);
  }

  return {
    url,
    password,
    close,
    [Symbol.asyncDispose]: close,
  };
}

async function drainLines(stream: ReadableStream<Uint8Array>, onLine: (line: string) => void): Promise<void> {
  const reader = stream.getReader();
  const decoder = new TextDecoder();
  let buffer = "";
  try {
    while (true) {
      const { value, done } = await reader.read();
      if (done) break;
      buffer += decoder.decode(value, { stream: true });
      let idx = buffer.indexOf("\n");
      while (idx !== -1) {
        onLine(buffer.slice(0, idx).replace(/\r$/, ""));
        buffer = buffer.slice(idx + 1);
        idx = buffer.indexOf("\n");
      }
    }
    buffer += decoder.decode();
    if (buffer.length > 0) onLine(buffer.replace(/\r$/, ""));
  } catch {
    // Ignore stream close errors during shutdown.
  } finally {
    reader.releaseLock();
  }
}

export async function runWorker(options: WorkerRunOptions): Promise<WorkerOutcome> {
  const secrets = [...options.secrets, options.server.password];
  if (options.signal?.aborted) {
    return {
      started: false,
      exitCode: null,
      timedOut: false,
      aborted: true,
      stdout: "",
      stderr: "",
      error: "OpenCode was stopped",
      metrics: emptyMetrics(),
    };
  }
  const environment = await buildClientEnvironment({
    workDir: options.workDir,
    runtimeDir: options.runtimeDir,
    server: options.server,
    hostEnv: options.hostEnv,
  });
  const promptBytes = new TextEncoder().encode(options.prompt);
  // Linux limits individual argv elements to MAX_ARG_STRLEN (128 KiB). Stream large prompts
  // over stdin instead of passing them as a positional argument so large polish tables never E2BIG.
  const passViaStdin = promptBytes.byteLength > 32_768;
  const args = [
    "run",
    "--server",
    options.server.url,
    "--format",
    "json",
    "--agent",
    options.agentName,
    "--model",
    options.model,
    "--title",
    options.title,
    "--archived",
    ...(passViaStdin ? [] : [options.prompt]),
  ];
  const command = new Deno.Command(options.opencode, {
    args,
    cwd: options.workDir,
    env: environment,
    clearEnv: true,
    stdin: passViaStdin ? "piped" : "null",
    stdout: "piped",
    stderr: "piped",
  });

  let child: Deno.ChildProcess;
  try {
    child = command.spawn();
  } catch (error) {
    return {
      started: false,
      exitCode: null,
      timedOut: false,
      aborted: options.signal?.aborted ?? false,
      stdout: "",
      stderr: "",
      error: redactSecrets(String(error), secrets),
      metrics: emptyMetrics(),
    };
  }

  if (passViaStdin) {
    const writer = child.stdin.getWriter();
    writer.write(promptBytes)
      .then(() => writer.close())
      .catch(() => {
        try {
          writer.releaseLock();
        } catch {
          // Ignore if child exited before draining stdin.
        }
      });
  }

  const stdoutLines: string[] = [];
  const stderr = toText(child.stderr);
  const startedAtMs = Date.now();
  let timedOut = false;
  let aborted = false;
  let fatalProviderError: string | undefined;
  const killer = createProcessTerminator(child);
  const timeout = setTimeout(() => {
    timedOut = true;
    killer.stop();
  }, options.timeoutMs);
  const abort = () => {
    aborted = true;
    killer.stop();
  };
  options.signal?.addEventListener("abort", abort, { once: true });

  const stdoutDrain = drainLines(child.stdout, (line) => {
    stdoutLines.push(line);
    if (fatalProviderError) return;
    const remainingTimeoutMs = Math.max(0, options.timeoutMs - (Date.now() - startedAtMs));
    const fatal = classifyFatalProviderEvent(line, {
      maxRetryWaitMs: options.maxRetryWaitMs,
      remainingTimeoutMs,
    });
    if (!fatal) return;
    fatalProviderError = redactSecrets(fatal, secrets);
    options.onFatalProviderError?.(fatalProviderError);
    killer.stop();
  });

  try {
    const status = await child.status;
    const [, rawStderr] = await Promise.all([stdoutDrain, stderr]);
    const rawStdout = stdoutLines.length > 0 ? `${stdoutLines.join("\n")}\n` : "";
    const metrics = parseWorkerEvents(rawStdout);
    metrics.errors = metrics.errors.map((entry) => redactSecrets(entry, secrets));
    return {
      started: true,
      exitCode: status.code,
      timedOut,
      aborted,
      ...(fatalProviderError ? { fatalProviderError } : {}),
      stdout: redactSecrets(rawStdout, secrets),
      stderr: redactSecrets(rawStderr, secrets),
      ...(status.code === 0 && !timedOut && !aborted && !fatalProviderError ? {} : {
        error: redactSecrets(
          fatalProviderError ??
            (timedOut
              ? `OpenCode timed out after ${formatTimeout(options.timeoutMs)}`
              : aborted
              ? "OpenCode was stopped"
              : `OpenCode exited with status ${status.code}`),
          secrets,
        ),
      }),
      metrics,
    };
  } catch (error) {
    return {
      started: true,
      exitCode: null,
      timedOut,
      aborted,
      stdout: "",
      stderr: "",
      error: redactSecrets(String(error), secrets),
      metrics: emptyMetrics(),
    };
  } finally {
    clearTimeout(timeout);
    killer.clear();
    options.signal?.removeEventListener("abort", abort);
  }
}

function createProcessTerminator(child: Deno.ChildProcess) {
  let killTimer: ReturnType<typeof setTimeout> | undefined;
  return {
    stop() {
      try {
        child.kill("SIGTERM");
      } catch {
        return;
      }
      killTimer ??= setTimeout(() => {
        try {
          child.kill("SIGKILL");
        } catch {
          // Process already exited.
        }
      }, 5_000);
    },
    clear() {
      if (killTimer !== undefined) clearTimeout(killTimer);
    },
  };
}

async function prepareBaseEnvironment(
  workDir: string,
  runtimeDir: string,
  hostEnv: Record<string, string>,
): Promise<Record<string, string>> {
  const home = join(runtimeDir, "home");
  const tmp = join(runtimeDir, "tmp");
  await Promise.all([
    Deno.mkdir(home, { recursive: true }),
    Deno.mkdir(join(runtimeDir, "config"), { recursive: true }),
    Deno.mkdir(join(runtimeDir, "data"), { recursive: true }),
    Deno.mkdir(join(runtimeDir, "cache"), { recursive: true }),
    Deno.mkdir(join(runtimeDir, "state"), { recursive: true }),
    Deno.mkdir(tmp, { recursive: true }),
  ]);

  const path = hostEnv.PATH;
  if (!path) throw new Error("PATH is required to launch OpenCode");
  return {
    HOME: home,
    XDG_CONFIG_HOME: join(runtimeDir, "config"),
    XDG_DATA_HOME: join(runtimeDir, "data"),
    XDG_CACHE_HOME: join(runtimeDir, "cache"),
    XDG_STATE_HOME: join(runtimeDir, "state"),
    TMPDIR: tmp,
    PWD: workDir,
    PATH: path,
    LANG: hostEnv.LANG ?? "C.UTF-8",
    LC_ALL: hostEnv.LC_ALL ?? "C.UTF-8",
    NO_COLOR: "1",
    TERM: "dumb",
    OPENCODE_DISABLE_AUTOUPDATE: "1",
    OPENCODE_DISABLE_MODELS_FETCH: "1",
  };
}

export async function buildClientEnvironment(
  options: {
    workDir: string;
    runtimeDir: string;
    server: OpenCodeServerConnection;
    hostEnv: Record<string, string>;
  },
): Promise<Record<string, string>> {
  const environment = await prepareBaseEnvironment(options.workDir, options.runtimeDir, options.hostEnv);
  environment.OPENCODE_SERVER_PASSWORD = options.server.password;
  return environment;
}

export async function buildServerEnvironment(
  options: {
    workDir: string;
    runtimeDir: string;
    credentials: Record<string, string>;
    hostEnv: Record<string, string>;
  },
): Promise<Record<string, string>> {
  const environment = await prepareBaseEnvironment(options.workDir, options.runtimeDir, options.hostEnv);
  for (const [name, value] of Object.entries(options.credentials)) {
    if (!value) throw new Error(`Required provider credential '${name}' is empty`);
    environment[name] = value;
  }
  for (const name of proxyEnvironment) {
    const value = options.hostEnv[name];
    if (value) environment[name] = value;
  }
  return environment;
}

export const DEFAULT_MAX_RETRY_WAIT_MS = 5 * 60_000;

export function classifyFatalProviderEvent(
  line: string,
  options: { maxRetryWaitMs?: number; remainingTimeoutMs?: number } = {},
): string | null {
  if (line.trim() === "") return null;
  let event: unknown;
  try {
    event = JSON.parse(line);
  } catch {
    return null;
  }
  if (event === null || typeof event !== "object") return null;
  const record = event as Record<string, unknown>;
  const errorObj = record.error !== null && typeof record.error === "object"
    ? (record.error as Record<string, unknown>)
    : null;
  if (!errorObj) return null;

  const errorType = typeof errorObj.type === "string" ? errorObj.type : "";
  const status = finiteNumber(errorObj.status);
  const message = typeof errorObj.message === "string" ? errorObj.message.trim() : "";

  if (record.type === "error" && (errorType === "provider.quota" || errorType === "provider.auth")) {
    const statusPart = status > 0 ? ` (HTTP ${status})` : "";
    return `Fatal ${errorType}${statusPart}: ${message || "provider rejected request"}`;
  }

  if (record.type === "retry") {
    const retryAfterMs = finiteNumber(errorObj.retryAfterMs);
    const nextRetryAt = finiteNumber(record.nextRetryAt);
    const timestamp = finiteNumber(record.timestamp);
    const waitMs = retryAfterMs > 0 ? retryAfterMs : nextRetryAt > timestamp ? nextRetryAt - timestamp : 0;
    const maxWait = options.maxRetryWaitMs ?? DEFAULT_MAX_RETRY_WAIT_MS;
    const limitMs = options.remainingTimeoutMs !== undefined ? Math.min(maxWait, options.remainingTimeoutMs) : maxWait;
    if (waitMs > limitMs) {
      return `Provider retry wait (${formatTimeout(waitMs)}) exceeds limit (${formatTimeout(limitMs)}): ${
        message || errorType || "rate limit exceeded"
      }`;
    }
  }

  return null;
}

export function parseWorkerEvents(stdout: string): WorkerMetrics {
  const metrics = emptyMetrics();
  for (const line of stdout.split(/\r?\n/)) {
    if (line.trim() === "") continue;
    let event: unknown;
    try {
      event = JSON.parse(line);
    } catch {
      continue;
    }
    if (event === null || typeof event !== "object") continue;
    const record = event as Record<string, unknown>;
    if (record.type === "tool_use") metrics.toolCalls++;
    if (record.type === "error") metrics.errors.push(JSON.stringify(record.error ?? record));
    if (record.type !== "step_finish") continue;
    metrics.steps++;
    const part = record.part;
    if (part === null || typeof part !== "object") continue;
    const usage = part as Record<string, unknown>;
    metrics.cost += finiteNumber(usage.cost);
    const tokens = usage.tokens;
    if (tokens === null || typeof tokens !== "object") continue;
    const tokenRecord = tokens as Record<string, unknown>;
    metrics.tokens.input += finiteNumber(tokenRecord.input);
    metrics.tokens.output += finiteNumber(tokenRecord.output);
    metrics.tokens.reasoning += finiteNumber(tokenRecord.reasoning);
    const cache = tokenRecord.cache;
    if (cache !== null && typeof cache === "object") {
      metrics.tokens.cacheRead += finiteNumber((cache as Record<string, unknown>).read);
    }
  }
  return metrics;
}

export function emptyMetrics(): WorkerMetrics {
  return {
    steps: 0,
    toolCalls: 0,
    tokens: { input: 0, output: 0, reasoning: 0, cacheRead: 0 },
    cost: 0,
    errors: [],
  };
}

function finiteNumber(value: unknown): number {
  const parsed = Number(value ?? 0);
  return Number.isFinite(parsed) ? parsed : 0;
}

function formatTimeout(timeoutMs: number): string {
  if (timeoutMs < 60_000) return `${Math.max(1, Math.round(timeoutMs / 1_000))} seconds`;
  return `${Math.round(timeoutMs / 60_000)} minutes`;
}
