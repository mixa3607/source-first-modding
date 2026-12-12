import {
  WebStandardStreamableHTTPServerTransport,
} from "@modelcontextprotocol/sdk/server/webStandardStreamableHttp.js";
import { join } from "@std/path";
import { createChecker } from "./checker.ts";
import { readBatchConfig, type ReadBatchConfigOptions } from "./config.ts";
import { openEvidence } from "./evidence.ts";
import { readGameImage } from "./game_image.ts";
import { openIdaSession } from "./ida.ts";
import { createCandidateMcp, createStallTracker, type TaskNote } from "./mcp_tools.ts";

const mcpPath = "/mcp";

export type StartServerOptions = ReadBatchConfigOptions & {
  signal?: AbortSignal;
  maxStalledChecks?: number;
  log?: (level: "info" | "warn", message: string) => void;
};

export async function startReconstructionServer(options: StartServerOptions = {}) {
  const config = await readBatchConfig(options);
  const layout = config.layout;

  await using startup = new AsyncDisposableStack();
  const evidence = startup.use(
    openEvidence({ ...layout, sourceRoot: await Deno.realPath(layout.sourceRoot), assembly: config.assembly }),
  );
  const image = await readGameImage(layout.gameAssembly);
  const candidates = config.tasks.map((task) => {
    const addresses = [...new Set(evidence.getMethodAddresses(task.fullType).map(({ ea }) => image.parseAddress(ea)))];
    if (addresses.length === 0) {
      throw new Error(`No native method addresses for ${config.assembly} type '${task.fullType}'`);
    }
    return { ...task, addresses };
  });

  await Deno.mkdir(config.workRoot, { recursive: true });
  const workDir = await Deno.makeTempDir({ dir: config.workRoot, prefix: ".work-" });
  startup.defer(async () => {
    try {
      await Deno.remove(workDir, { recursive: true });
    } catch (error) {
      if (!(error instanceof Deno.errors.NotFound)) throw error;
    }
  });
  const ida = startup.use(
    await openIdaSession(config.idaUrl, layout.idaDatabase, workDir, image, {
      configuredHelpers: config.hexraysHelpers,
      log: options.log,
    }),
  );
  const prepareCheck = createChecker(
    config.checkerDll,
    layout.repoRoot,
    config.workspaceRoot,
    workDir,
    ida,
    evidence.resolveStringLiteral,
    config.assembly,
  );
  const activeChecks = new Set<Promise<unknown>>();
  let shutdown: Promise<void> | undefined;
  startup.defer(async () => {
    await Promise.allSettled(activeChecks);
  });

  const maxStalledChecks = options.maxStalledChecks ?? 0;
  const entries = candidates.map(({ fullType, directory, sourcePath, addresses }) => {
    const token = crypto.randomUUID();
    const authorization = `Bearer ${token}`;
    const nativeFactsPath = join(workDir, `${token}.native-facts.json`);
    const notesPath = join(workDir, `${token}.notes.jsonl`);
    const runCheck = prepareCheck(fullType, addresses, sourcePath, nativeFactsPath);
    const stallTracker = maxStalledChecks > 0 ? createStallTracker(maxStalledChecks) : undefined;
    let stallListener: ((reason: string) => void) | undefined;
    let pendingStallReason: string | undefined;

    async function check(signal?: AbortSignal) {
      if (shutdown) throw new Error("Reconstruction server is shutting down");
      const checkSignal = options.signal && signal
        ? AbortSignal.any([options.signal, signal])
        : signal ?? options.signal;
      const pending = runCheck(checkSignal);
      activeChecks.add(pending);
      try {
        return await pending;
      } finally {
        activeChecks.delete(pending);
      }
    }
    async function recordNote(note: TaskNote): Promise<void> {
      if (shutdown) throw new Error("Reconstruction server is shutting down");
      await Deno.writeTextFile(notesPath, JSON.stringify(note) + "\n", { append: true, mode: 0o600 });
    }
    function triggerStall(reason: string): void {
      pendingStallReason = reason;
      stallListener?.(reason);
    }
    function setStallListener(listener: (reason: string) => void): void {
      stallListener = listener;
      if (pendingStallReason !== undefined) listener(pendingStallReason);
    }
    return {
      fullType,
      directory,
      workspaceRoot: config.workspaceRoot,
      sourcePath,
      authorization,
      nativeFactsPath,
      notesPath,
      check,
      recordNote,
      stallTracker,
      onStall: triggerStall,
      setStallListener,
    };
  });
  const byAuthorization = new Map(entries.map((entry) => [entry.authorization, entry]));

  const http = Deno.serve({ hostname: "127.0.0.1", port: 0, onListen() {} }, async (request) => {
    if (new URL(request.url).pathname !== mcpPath) return new Response("Not found", { status: 404 });
    const authorization = request.headers.get("authorization");
    const candidate = authorization && byAuthorization.get(authorization);
    if (!candidate) return new Response("Not found", { status: 404 });
    if (request.method !== "POST") return new Response(null, { status: 405, headers: { Allow: "POST" } });

    const server = createCandidateMcp(candidate, { evidence, ida, image, hexraysHelpers: ida.hexraysHelpers });
    try {
      const transport = new WebStandardStreamableHTTPServerTransport({ enableJsonResponse: true });
      await server.connect(transport);
      return await transport.handleRequest(request);
    } finally {
      await server.close();
    }
  });
  startup.defer(() => http.shutdown());

  const url = `http://${http.addr.hostname}:${http.addr.port}${mcpPath}`;
  const tasks = entries.map((
    { fullType, directory, authorization, nativeFactsPath, notesPath, check, setStallListener },
  ) => ({
    connection: { fullType, directory, url, headers: { Authorization: authorization }, nativeFactsPath, notesPath },
    check,
    onStall: setStallListener,
  }));
  const resources = startup.move();
  function close(): Promise<void> {
    return shutdown ??= resources.disposeAsync();
  }
  return { tasks, close, [Symbol.asyncDispose]: close };
}
