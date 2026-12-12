import { join } from "@std/path";
import { startAuthenticatedMcpHttpServer } from "../lib/mcp_http.ts";
import type { McpConnection } from "../lib/opencode.ts";
import { createChecker } from "./checker.ts";
import { readBatchConfig, type ReadBatchConfigOptions } from "./config.ts";
import { openEvidence } from "./evidence.ts";
import { readGameImage } from "./game_image.ts";
import { openIdaSession } from "./ida.ts";
import { type Candidate, createCandidateMcp, createStallTracker, type TaskNote } from "./mcp_tools.ts";

export type StartServerOptions = ReadBatchConfigOptions & {
  signal?: AbortSignal;
  maxStalledChecks?: number;
  log?: (level: "info" | "warn", message: string) => void;
};

export interface ReconstructionSlotHandle {
  index: number;
  directory: string;
  sourcePath: string;
  connection: McpConnection;
  bindTask: (taskIndex: number) => void;
  unbindTask: () => void;
}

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
  const entries = candidates.map(({ fullType, directory, sourcePath: initialSourcePath, addresses }) => {
    const token = crypto.randomUUID();
    const authorization = `Bearer ${token}`;
    const nativeFactsPath = join(workDir, `${token}.native-facts.json`);
    const notesPath = join(workDir, `${token}.notes.jsonl`);
    let currentSourcePath = initialSourcePath;
    let runCheck = initialSourcePath ? prepareCheck(fullType, addresses, initialSourcePath, nativeFactsPath) : null;
    const stallTracker = maxStalledChecks > 0 ? createStallTracker(maxStalledChecks) : undefined;
    let stallListener: ((reason: string) => void) | undefined;
    let pendingStallReason: string | undefined;
    let toolPrefix: string | undefined;

    function bindSource(sourcePath: string, mcpServerName?: string): void {
      currentSourcePath = sourcePath;
      toolPrefix = mcpServerName;
      runCheck = prepareCheck(fullType, addresses, sourcePath, nativeFactsPath);
    }

    async function check(signal?: AbortSignal) {
      if (shutdown) throw new Error("Reconstruction server is shutting down");
      if (!runCheck) throw new Error(`Task '${fullType}' is not bound to a candidate source path`);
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
      get sourcePath() {
        return currentSourcePath;
      },
      get toolPrefix() {
        return toolPrefix;
      },
      authorization,
      nativeFactsPath,
      notesPath,
      bindSource,
      check,
      recordNote,
      stallTracker,
      onStall: triggerStall,
      setStallListener,
    };
  });

  const byAuthorization = new Map<string, () => Candidate>();
  let slotEntries: Array<{
    index: number;
    directory: string;
    sourcePath: string;
    authorization: string;
    bindTask: (taskIndex: number) => void;
    unbindTask: () => void;
  }> = [];

  if (config.slots && config.slots.length > 0) {
    slotEntries = config.slots.map((slot, index) => {
      const authorization = `Bearer ${crypto.randomUUID()}`;
      let active: Candidate | null = null;
      byAuthorization.set(authorization, () => {
        if (!active) throw new Error(`No active reconstruction task is bound to slot ${index}`);
        return active;
      });
      return {
        index,
        directory: slot.directory,
        sourcePath: slot.sourcePath,
        authorization,
        bindTask(taskIndex: number) {
          const entry = entries[taskIndex];
          if (!entry) throw new Error(`Unknown reconstruction task index: ${taskIndex}`);
          entry.bindSource(slot.sourcePath, slot.mcpServerName);
          active = entry;
        },
        unbindTask() {
          active = null;
        },
      };
    });
  } else {
    for (const entry of entries) {
      byAuthorization.set(entry.authorization, () => entry);
    }
  }

  const http = startAuthenticatedMcpHttpServer({
    entries: byAuthorization,
    createServer: (resolveCandidate) =>
      createCandidateMcp(resolveCandidate, { evidence, ida, image, hexraysHelpers: ida.hexraysHelpers }),
  });
  startup.defer(() => http.close());

  const tasks = entries.map((
    { fullType, directory, authorization, nativeFactsPath, notesPath, check, setStallListener },
  ) => ({
    connection: {
      fullType,
      directory,
      url: http.url,
      headers: { Authorization: authorization },
      nativeFactsPath,
      notesPath,
    },
    check,
    onStall: setStallListener,
  }));
  const slots: ReconstructionSlotHandle[] = slotEntries.map((slot) => ({
    index: slot.index,
    directory: slot.directory,
    sourcePath: slot.sourcePath,
    connection: { url: http.url, headers: { Authorization: slot.authorization } },
    bindTask: slot.bindTask,
    unbindTask: slot.unbindTask,
  }));

  const resources = startup.move();
  function close(): Promise<void> {
    return shutdown ??= resources.disposeAsync();
  }
  return { tasks, slots, close, [Symbol.asyncDispose]: close };
}
