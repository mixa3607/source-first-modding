import { join } from "@std/path";
import { ActiveTaskTracker, type McpConnection, startAuthenticatedMcpHttpServer } from "../mcp.ts";
import { removeIfExists } from "../paths.ts";
import type { ReconstructionBackend, ReconstructLogger } from "./backend.ts";
import type { CheckReport } from "./checker.ts";
import { type GameLayout, validateCandidateDir } from "./config.ts";
import { emptyHexRaysHelpers, type HexRaysHelpers } from "./hexrays.ts";
import { openIl2CppBackend } from "./il2cpp_backend.ts";
import { type Candidate, createCandidateMcp, createStallTracker, type TaskNote } from "./mcp_tools.ts";
import { openMonoBackend } from "./mono_backend.ts";
import { parseFullType } from "./types.ts";

export interface ReconstructionTaskSpec {
  fullType: string;
  directory?: string;
}

export interface ReconstructionSlotSpec {
  directory: string;
  mcpServerName?: string;
}

export interface StartReconstructionServerOptions {
  layout: GameLayout;
  assembly?: string;
  idaUrl?: URL | string | null;
  hexraysHelpers?: HexRaysHelpers;
  workspaceRoot: string;
  workRoot: string;
  tasks: readonly ReconstructionTaskSpec[];
  slots?: readonly ReconstructionSlotSpec[];
  maxStalledChecks?: number;
  signal?: AbortSignal;
  logger?: ReconstructLogger;
}

export interface ReconstructionTaskConnection extends McpConnection {
  fullType: string;
  directory: string;
  nativeFactsPath: string | null;
  notesPath: string;
}

export interface ReconstructionTaskHandle {
  fullType: string;
  directory?: string;
  nativeFactsPath: string | null;
  notesPath: string;
  connection?: ReconstructionTaskConnection;
  check: (signal?: AbortSignal) => Promise<CheckReport>;
  onStall: (listener: (reason: string) => void) => void;
}

export interface ReconstructionSlotHandle {
  index: number;
  directory: string;
  sourcePath: string;
  connection: McpConnection;
  bindTask: (taskIndex: number) => void;
  unbindTask: () => void;
}

export async function startReconstructionServer(options: StartReconstructionServerOptions) {
  if (options.tasks.length === 0) {
    throw new Error("Reconstruction server requires at least one task");
  }
  const assembly = options.assembly?.trim() || "Assembly-CSharp";
  const layout = options.layout;
  const idaUrl = typeof options.idaUrl === "string" ? new URL(options.idaUrl) : options.idaUrl ?? null;
  const hexraysHelpers: HexRaysHelpers = options.hexraysHelpers ?? {
    ...emptyHexRaysHelpers,
    gcWriteBarrierGlobals: [],
  };
  const workspaceRoot = await Deno.realPath(options.workspaceRoot);

  const isSlotted = Boolean(options.slots && options.slots.length > 0);
  const validatedSlots: { directory: string; mcpServerName?: string; sourcePath: string }[] = [];
  const validatedTasks: { fullType: string; directory?: string; sourcePath?: string }[] = [];

  if (isSlotted) {
    const slotPaths = new Set<string>();
    for (const slot of options.slots!) {
      const sourcePath = await validateCandidateDir(workspaceRoot, slot.directory, slotPaths);
      validatedSlots.push({ ...slot, sourcePath });
    }
    for (const task of options.tasks) {
      parseFullType(task.fullType);
      validatedTasks.push({ fullType: task.fullType });
    }
  } else {
    const taskPaths = new Set<string>();
    for (const task of options.tasks) {
      parseFullType(task.fullType);
      if (!task.directory) {
        throw new Error(`Task '${task.fullType}' requires a directory when slots are not configured`);
      }
      const sourcePath = await validateCandidateDir(workspaceRoot, task.directory, taskPaths);
      validatedTasks.push({ fullType: task.fullType, directory: task.directory, sourcePath });
    }
  }

  await using startup = new AsyncDisposableStack();

  await Deno.mkdir(options.workRoot, { recursive: true });
  const workDir = await Deno.makeTempDir({ dir: options.workRoot, prefix: ".work-" });
  startup.defer(() => removeIfExists(workDir, { recursive: true }));

  const backend = startup.use(
    await createBackend({
      layout,
      assembly,
      idaUrl,
      hexraysHelpers,
      workspaceRoot,
      workDir,
      logger: options.logger,
    }),
  );
  for (const task of validatedTasks) {
    backend.validateTask(task.fullType);
  }

  const activeChecks = new ActiveTaskTracker();
  let shutdown: Promise<void> | undefined;
  startup.defer(() => activeChecks.drain());

  const maxStalledChecks = options.maxStalledChecks ?? 0;
  const entries = validatedTasks.map(({ fullType, directory, sourcePath: initialSourcePath }) => {
    const taskId = crypto.randomUUID();
    const authorization = isSlotted ? undefined : `Bearer ${taskId}`;
    const nativeFactsPath = backend.kind === "il2cpp" ? join(workDir, `${taskId}.native-facts.json`) : null;
    const notesPath = join(workDir, `${taskId}.notes.jsonl`);
    let currentSourcePath = initialSourcePath ?? "";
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
      workspaceRoot,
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

  if (isSlotted) {
    slotEntries = validatedSlots.map((slot, index) => {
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
      byAuthorization.set(entry.authorization!, () => entry);
    }
  }

  const http = startAuthenticatedMcpHttpServer({
    entries: byAuthorization,
    createServer: (resolveCandidate) => createCandidateMcp(resolveCandidate, backend),
  });
  startup.defer(() => http.close());

  const tasks: ReconstructionTaskHandle[] = entries.map((
    { fullType, directory, authorization, nativeFactsPath, notesPath, check, setStallListener },
  ) => ({
    fullType,
    ...(directory !== undefined ? { directory } : {}),
    nativeFactsPath,
    notesPath,
    ...(authorization !== undefined && directory !== undefined
      ? {
        connection: {
          fullType,
          directory,
          url: http.url,
          headers: { Authorization: authorization },
          nativeFactsPath,
          notesPath,
        },
      }
      : {}),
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

async function createBackend(options: {
  layout: GameLayout;
  assembly: string;
  idaUrl: URL | null;
  hexraysHelpers: HexRaysHelpers;
  workspaceRoot: string;
  workDir: string;
  logger?: ReconstructLogger;
}): Promise<ReconstructionBackend> {
  const { layout, assembly, idaUrl, hexraysHelpers, workspaceRoot, workDir, logger } = options;
  if (layout.scriptingBackend === "mono") {
    if (!layout.managedDir) {
      throw new Error("Mono reconstruction backend requires datasets.managedDir");
    }
    return await openMonoBackend({
      repoRoot: layout.repoRoot,
      assembly,
      workspaceRoot,
      workDir,
      sourceRoot: layout.sourceRoot,
      managedDir: layout.managedDir,
      unityDatabase: layout.unityDatabase,
      logger,
    });
  }

  if (!idaUrl || !layout.gameAssembly || !layout.idaDatabase || !layout.il2cppDatabase) {
    throw new Error(
      "IL2CPP reconstruction backend requires mcp.idaPro.url, datasets.gameAssembly, datasets.idaDatabase, and datasets.il2cppDatabase",
    );
  }
  const cpp2ilOutputDir = layout.cpp2ilOutput ?? join(layout.repoRoot, "extracted", "cpp2il", "output");
  return await openIl2CppBackend({
    repoRoot: layout.repoRoot,
    assembly,
    workspaceRoot,
    workDir,
    sourceRoot: layout.sourceRoot,
    gameAssembly: layout.gameAssembly,
    idaDatabase: layout.idaDatabase,
    il2cppDatabase: layout.il2cppDatabase,
    recoveryReportPath: join(cpp2ilOutputDir, "recovery-report.json"),
    unityDatabase: layout.unityDatabase,
    idaUrl,
    hexraysHelpers,
    logger,
  });
}
