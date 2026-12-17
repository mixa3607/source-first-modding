import { join } from "@std/path";
import { ActiveTaskTracker, startAuthenticatedMcpHttpServer } from "../mcp.ts";
import type { McpConnection } from "../opencode/config.ts";
import { removeIfExists } from "../paths.ts";
import type { ReconstructionBackend, ReconstructLogger } from "./backend.ts";
import { readBatchConfig, type ReadBatchConfigOptions } from "./config.ts";
import { openIl2CppBackend } from "./il2cpp_backend.ts";
import { type Candidate, createCandidateMcp, createStallTracker, type TaskNote } from "./mcp_tools.ts";
import { openMonoBackend } from "./mono_backend.ts";

export type StartServerOptions = ReadBatchConfigOptions & {
  signal?: AbortSignal;
  maxStalledChecks?: number;
  logger?: ReconstructLogger;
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

  await Deno.mkdir(config.workRoot, { recursive: true });
  const workDir = await Deno.makeTempDir({ dir: config.workRoot, prefix: ".work-" });
  startup.defer(() => removeIfExists(workDir, { recursive: true }));

  const backend = startup.use(await createBackend(config, workDir, options.logger));
  for (const task of config.tasks) {
    backend.validateTask(task.fullType);
  }

  const activeChecks = new ActiveTaskTracker();
  let shutdown: Promise<void> | undefined;
  startup.defer(() => activeChecks.drain());

  const maxStalledChecks = options.maxStalledChecks ?? 0;
  const entries = config.tasks.map(({ fullType, directory, sourcePath: initialSourcePath }) => {
    const token = crypto.randomUUID();
    const authorization = `Bearer ${token}`;
    const nativeFactsPath = join(workDir, `${token}.native-facts.json`);
    const notesPath = join(workDir, `${token}.notes.jsonl`);
    let currentSourcePath = initialSourcePath;
    let runCheck = initialSourcePath ? backend.prepareCheck(fullType, initialSourcePath, nativeFactsPath) : null;
    const stallTracker = maxStalledChecks > 0 ? createStallTracker(maxStalledChecks) : undefined;
    let stallListener: ((reason: string) => void) | undefined;
    let pendingStallReason: string | undefined;
    let toolPrefix: string | undefined;

    function bindSource(sourcePath: string, mcpServerName?: string): void {
      currentSourcePath = sourcePath;
      toolPrefix = mcpServerName;
      runCheck = backend.prepareCheck(fullType, sourcePath, nativeFactsPath);
    }

    function check(signal?: AbortSignal) {
      if (shutdown) throw new Error("Reconstruction server is shutting down");
      if (!runCheck) throw new Error(`Task '${fullType}' is not bound to a candidate source path`);
      const checkSignal = options.signal && signal
        ? AbortSignal.any([options.signal, signal])
        : signal ?? options.signal;
      return activeChecks.track(runCheck(checkSignal));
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
    createServer: (resolveCandidate) => createCandidateMcp(resolveCandidate, backend),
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
  return { scriptingBackend: layout.scriptingBackend, tasks, slots, close, [Symbol.asyncDispose]: close };
}

async function createBackend(
  config: Awaited<ReturnType<typeof readBatchConfig>>,
  workDir: string,
  logger?: ReconstructLogger,
): Promise<ReconstructionBackend> {
  const { layout } = config;
  if (config.scriptingBackend === "mono") {
    if (!layout.managedDir) {
      throw new Error("Mono reconstruction backend requires datasets.managedDir (or game.dataDir)");
    }
    return await openMonoBackend({
      repoRoot: layout.repoRoot,
      assembly: config.assembly,
      workspaceRoot: config.workspaceRoot,
      workDir,
      sourceRoot: layout.sourceRoot,
      managedDir: layout.managedDir,
      unityDatabase: layout.unityDatabase,
      logger,
    });
  }

  if (!config.idaUrl || !layout.gameAssembly || !layout.idaDatabase || !layout.il2cppDatabase) {
    throw new Error(
      "IL2CPP reconstruction backend requires mcp.idaPro.url, datasets.gameAssembly, datasets.idaDatabase, and datasets.il2cppDatabase",
    );
  }
  const cpp2ilOutputDir = layout.cpp2ilOutput ?? join(layout.repoRoot, "extracted", "cpp2il", "output");
  return await openIl2CppBackend({
    repoRoot: layout.repoRoot,
    assembly: config.assembly,
    workspaceRoot: config.workspaceRoot,
    workDir,
    sourceRoot: layout.sourceRoot,
    gameAssembly: layout.gameAssembly,
    idaDatabase: layout.idaDatabase,
    il2cppDatabase: layout.il2cppDatabase,
    recoveryReportPath: join(cpp2ilOutputDir, "recovery-report.json"),
    unityDatabase: layout.unityDatabase,
    idaUrl: config.idaUrl,
    hexraysHelpers: config.hexraysHelpers,
    logger,
  });
}
