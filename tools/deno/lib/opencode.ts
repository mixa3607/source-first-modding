import { extractYaml } from "@std/front-matter";
import { basename, join, resolve } from "@std/path";
import { toText } from "@std/streams";
import { z } from "zod";
import { httpUrl } from "./config.ts";
import { assertFileExists, assertFileWithin, isWithin } from "./paths.ts";
import type { ModelSelection } from "./reconstruction.ts";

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

export const gameIdentitySchema = z.object({
  name: z.string().trim().min(1),
  version: z.string().trim().min(1),
  unityVersion: z.string().trim().min(1),
});

const agentFrontmatterSchema = z.strictObject({
  description: z.string().trim().min(1),
  mode: z.literal("primary"),
});

export type ProviderConfig = z.infer<typeof providerSchema>;
export type ProvidersMap = z.infer<typeof providersMapSchema>;
export type OpenCodeSection = z.infer<typeof openCodeSectionSchema>;
export type GameIdentity = z.infer<typeof gameIdentitySchema>;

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
  config?: Record<string, unknown>;
  server?: OpenCodeServerConnection;
  prompt: string;
  title: string;
  timeoutMs: number;
  credentials?: Record<string, string>;
  hostEnv: Record<string, string>;
  secrets: Iterable<string>;
  signal?: AbortSignal;
}

export interface WorkerOutcome {
  started: boolean;
  exitCode: number | null;
  timedOut: boolean;
  aborted: boolean;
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

export class Semaphore {
  #active = 0;
  readonly #limit: number;
  readonly #waiters: Array<() => void> = [];

  constructor(limit: number) {
    if (!Number.isInteger(limit) || limit < 1) {
      throw new Error(`Semaphore limit must be a positive integer, got ${limit}`);
    }
    this.#limit = limit;
  }

  async run<T>(fn: () => Promise<T>, signal?: AbortSignal): Promise<T> {
    if (signal?.aborted) throw signal.reason ?? new DOMException("Aborted", "AbortError");
    if (this.#active >= this.#limit) {
      await new Promise<void>((resolveWaiter, rejectWaiter) => {
        const onAcquire = () => {
          signal?.removeEventListener("abort", onAbort);
          resolveWaiter();
        };
        const onAbort = () => {
          const idx = this.#waiters.indexOf(onAcquire);
          if (idx >= 0) this.#waiters.splice(idx, 1);
          rejectWaiter(signal?.reason ?? new DOMException("Aborted", "AbortError"));
        };
        signal?.addEventListener("abort", onAbort, { once: true });
        this.#waiters.push(onAcquire);
      });
    } else {
      this.#active++;
    }
    try {
      return await fn();
    } finally {
      const next = this.#waiters.shift();
      if (next) {
        next();
      } else {
        this.#active--;
      }
    }
  }
}

export async function runWithSlots<T>(
  slotCount: number,
  items: readonly T[],
  worker: (item: T, slotIndex: number) => Promise<void>,
): Promise<void> {
  const count = Math.min(slotCount, items.length);
  if (count <= 0) return;
  let nextIndex = 0;
  const runners = Array.from({ length: count }, async (_, slotIndex) => {
    while (nextIndex < items.length) {
      const current = nextIndex++;
      await worker(items[current], slotIndex);
    }
  });
  await Promise.all(runners);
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

  const environment = await buildWorkerEnvironment({
    workDir: options.workDir,
    runtimeDir: options.runtimeDir,
    config: options.config,
    credentials: options.credentials,
    hostEnv: options.hostEnv,
  });
  delete environment.OPENCODE_CONFIG_CONTENT;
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
  let killTimer: ReturnType<typeof setTimeout> | undefined;
  const terminate = () => {
    try {
      child.kill("SIGTERM");
    } catch {
      return;
    }
    killTimer ??= setTimeout(() => {
      try {
        child.kill("SIGKILL");
      } catch {
        // Already exited.
      }
    }, 5_000);
  };

  let resolveUrl!: (url: string) => void;
  let rejectUrl!: (error: Error) => void;
  const urlPromise = new Promise<string>((res, rej) => {
    resolveUrl = res;
    rejectUrl = rej;
  });

  const startupLogs: string[] = [];
  const handleLine = (line: string) => {
    if (startupLogs.length < 40) startupLogs.push(line);
    const match = /server listening on (http:\/\/127\.0\.0\.1:\d+)/.exec(line);
    if (match) resolveUrl(match[1]);
  };

  const stdoutDrain = drainLines(child.stdout, handleLine);
  const stderrDrain = drainLines(child.stderr, handleLine);
  const statusPromise = child.status.then((status) => {
    rejectUrl(
      new Error(
        `OpenCode server exited prematurely with status ${status.code}: ${
          redactSecrets(startupLogs.join("\n"), secrets)
        }`,
      ),
    );
    return status;
  });

  const startupTimeoutMs = options.startupTimeoutMs ?? 30_000;
  const startupTimer = setTimeout(() => {
    rejectUrl(
      new Error(
        `Timed out waiting for OpenCode server after ${formatTimeout(startupTimeoutMs)}: ${
          redactSecrets(startupLogs.join("\n"), secrets)
        }`,
      ),
    );
  }, startupTimeoutMs);

  const onAbort = () => {
    rejectUrl(new Error("OpenCode server start was aborted"));
    terminate();
  };
  options.signal?.addEventListener("abort", onAbort, { once: true });

  async function close(): Promise<void> {
    if (closed) return;
    closed = true;
    options.signal?.removeEventListener("abort", onAbort);
    terminate();
    await Promise.allSettled([statusPromise, stdoutDrain, stderrDrain]);
    if (killTimer !== undefined) clearTimeout(killTimer);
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
  const secrets = [...options.secrets, ...(options.server ? [options.server.password] : [])];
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
  const environment = options.server
    ? await buildClientEnvironment({
      workDir: options.workDir,
      runtimeDir: options.runtimeDir,
      server: options.server,
      hostEnv: options.hostEnv,
    })
    : await buildWorkerEnvironment({
      workDir: options.workDir,
      runtimeDir: options.runtimeDir,
      config: options.config ?? {},
      credentials: options.credentials ?? {},
      hostEnv: options.hostEnv,
    });
  const modeArgs = options.server ? ["--server", options.server.url] : ["--standalone"];
  const command = new Deno.Command(options.opencode, {
    args: [
      "run",
      ...modeArgs,
      "--format",
      "json",
      "--agent",
      options.agentName,
      "--model",
      options.model,
      "--title",
      options.title,
      "--archived",
      options.prompt,
    ],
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

  const stdout = toText(child.stdout);
  const stderr = toText(child.stderr);
  let timedOut = false;
  let aborted = false;
  let killTimer: ReturnType<typeof setTimeout> | undefined;
  const stop = () => {
    try {
      child.kill("SIGTERM");
    } catch {
      return;
    }
    killTimer ??= setTimeout(() => {
      try {
        child.kill("SIGKILL");
      } catch {
        // The process already exited.
      }
    }, 5_000);
  };
  const timeout = setTimeout(() => {
    timedOut = true;
    stop();
  }, options.timeoutMs);
  const abort = () => {
    aborted = true;
    stop();
  };
  options.signal?.addEventListener("abort", abort, { once: true });

  try {
    const status = await child.status;
    const [rawStdout, rawStderr] = await Promise.all([stdout, stderr]);
    const metrics = parseWorkerEvents(rawStdout);
    metrics.errors = metrics.errors.map((entry) => redactSecrets(entry, secrets));
    return {
      started: true,
      exitCode: status.code,
      timedOut,
      aborted,
      stdout: redactSecrets(rawStdout, secrets),
      stderr: redactSecrets(rawStderr, secrets),
      ...(status.code === 0 && !timedOut && !aborted ? {} : {
        error: redactSecrets(
          timedOut
            ? `OpenCode timed out after ${formatTimeout(options.timeoutMs)}`
            : aborted
            ? "OpenCode was stopped"
            : `OpenCode exited with status ${status.code}`,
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
    if (killTimer !== undefined) clearTimeout(killTimer);
    options.signal?.removeEventListener("abort", abort);
  }
}

export async function buildClientEnvironment(
  options: {
    workDir: string;
    runtimeDir: string;
    server: OpenCodeServerConnection;
    hostEnv: Record<string, string>;
  },
): Promise<Record<string, string>> {
  const home = join(options.runtimeDir, "home");
  const tmp = join(options.runtimeDir, "tmp");
  await Promise.all([
    Deno.mkdir(home, { recursive: true }),
    Deno.mkdir(join(options.runtimeDir, "config"), { recursive: true }),
    Deno.mkdir(join(options.runtimeDir, "data"), { recursive: true }),
    Deno.mkdir(join(options.runtimeDir, "cache"), { recursive: true }),
    Deno.mkdir(join(options.runtimeDir, "state"), { recursive: true }),
    Deno.mkdir(tmp, { recursive: true }),
  ]);

  const path = options.hostEnv.PATH;
  if (!path) throw new Error("PATH is required to launch OpenCode");
  return {
    HOME: home,
    XDG_CONFIG_HOME: join(options.runtimeDir, "config"),
    XDG_DATA_HOME: join(options.runtimeDir, "data"),
    XDG_CACHE_HOME: join(options.runtimeDir, "cache"),
    XDG_STATE_HOME: join(options.runtimeDir, "state"),
    TMPDIR: tmp,
    PWD: options.workDir,
    PATH: path,
    LANG: options.hostEnv.LANG ?? "C.UTF-8",
    LC_ALL: options.hostEnv.LC_ALL ?? "C.UTF-8",
    NO_COLOR: "1",
    TERM: "dumb",
    OPENCODE_SERVER_PASSWORD: options.server.password,
    OPENCODE_DISABLE_AUTOUPDATE: "1",
    OPENCODE_DISABLE_MODELS_FETCH: "1",
  };
}

export async function buildWorkerEnvironment(
  options: {
    workDir: string;
    runtimeDir: string;
    config: Record<string, unknown>;
    credentials: Record<string, string>;
    hostEnv: Record<string, string>;
  },
): Promise<Record<string, string>> {
  const home = join(options.runtimeDir, "home");
  const tmp = join(options.runtimeDir, "tmp");
  await Promise.all([
    Deno.mkdir(home, { recursive: true }),
    Deno.mkdir(join(options.runtimeDir, "config"), { recursive: true }),
    Deno.mkdir(join(options.runtimeDir, "data"), { recursive: true }),
    Deno.mkdir(join(options.runtimeDir, "cache"), { recursive: true }),
    Deno.mkdir(join(options.runtimeDir, "state"), { recursive: true }),
    Deno.mkdir(tmp, { recursive: true }),
  ]);

  const path = options.hostEnv.PATH;
  if (!path) throw new Error("PATH is required to launch OpenCode");
  const environment: Record<string, string> = {
    HOME: home,
    XDG_CONFIG_HOME: join(options.runtimeDir, "config"),
    XDG_DATA_HOME: join(options.runtimeDir, "data"),
    XDG_CACHE_HOME: join(options.runtimeDir, "cache"),
    XDG_STATE_HOME: join(options.runtimeDir, "state"),
    TMPDIR: tmp,
    PWD: options.workDir,
    PATH: path,
    LANG: options.hostEnv.LANG ?? "C.UTF-8",
    LC_ALL: options.hostEnv.LC_ALL ?? "C.UTF-8",
    NO_COLOR: "1",
    TERM: "dumb",
    OPENCODE_CONFIG_CONTENT: JSON.stringify(options.config),
    OPENCODE_DISABLE_AUTOUPDATE: "1",
    OPENCODE_DISABLE_MODELS_FETCH: "1",
  };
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

export async function createExclusiveDir(parent: string, name: string): Promise<string> {
  if (name === "" || name === "." || name === ".." || ["/", "\\", "\0"].some((part) => name.includes(part))) {
    throw new Error(`Invalid directory name: ${JSON.stringify(name)}`);
  }
  await Deno.mkdir(parent, { recursive: true });
  const directory = resolve(parent, name);
  if (!isWithin(resolve(parent), directory)) throw new Error(`Directory escapes its parent: ${name}`);
  await Deno.mkdir(directory);
  return directory;
}

export async function writeNewText(path: string, text: string): Promise<void> {
  await Deno.writeTextFile(path, text, { createNew: true });
}

export async function copyFileNew(source: string, destination: string, confinedRoot?: string): Promise<void> {
  const verified = confinedRoot
    ? await assertFileWithin(confinedRoot, source)
    : (await assertFileExists(source), source);
  await Deno.writeFile(destination, await Deno.readFile(verified), { createNew: true });
}

export function sanitizeName(value: string, maxLength = 80): string {
  const cleaned = value.replaceAll(/[^A-Za-z0-9._-]+/g, "_").replaceAll(/^[._]+|[._]+$/g, "");
  return (cleaned || "task").slice(0, maxLength);
}

function finiteNumber(value: unknown): number {
  const parsed = Number(value ?? 0);
  return Number.isFinite(parsed) ? parsed : 0;
}

function formatTimeout(timeoutMs: number): string {
  if (timeoutMs < 60_000) return `${Math.max(1, Math.round(timeoutMs / 1_000))} seconds`;
  return `${Math.round(timeoutMs / 60_000)} minutes`;
}
