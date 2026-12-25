import { McpServer } from "@modelcontextprotocol/sdk/server/mcp.js";
import type { Semaphore } from "../lib/concurrency.ts";
import { ActiveTaskTracker, type McpConnection, runMcpTool, startAuthenticatedMcpHttpServer } from "../lib/mcp.ts";
import { applyAndVerifyPlan, type ApplyResult, formatApplyReport } from "./sfm_polish.ts";

export interface VerificationAttempt {
  attempt: number;
  timestamp: string;
  passed: boolean;
  appliedRenames: number;
  appliedComments: number;
  validationErrors: string[];
  compileErrors: string[];
  ilDiffsCount: number;
  ilDiffsSample: ApplyResult["ilDiffs"];
  elapsedMs: number;
}

export interface PolishActiveTaskSpec {
  targetPath: string;
  planPath: string;
  polishedOutputPath: string;
}

export interface LastVerifiedPlan {
  planText: string;
  result: ApplyResult;
}

export interface PolishSlotUnbindResult {
  attempts: VerificationAttempt[];
  lastVerified: LastVerifiedPlan | null;
}

export interface PolishMcpSlotHandle {
  index: number;
  connection: McpConnection;
  bindTask: (task: PolishActiveTaskSpec) => void;
  unbindTask: () => PolishSlotUnbindResult;
}

export function startPolishMcpServer(options: {
  repoRoot: string;
  projectPath: string;
  assembly?: string;
  renameObfuscatedPrivateMembers?: boolean;
  slotCount: number;
  verifySemaphore: Semaphore;
  signal?: AbortSignal;
}) {
  const activeChecks = new ActiveTaskTracker();
  let shutdown: Promise<void> | undefined;

  const entries = Array.from({ length: options.slotCount }, (_, index) => {
    const token = crypto.randomUUID();
    const authorization = `Bearer ${token}`;
    let activeTask: PolishActiveTaskSpec | null = null;
    let attempts: VerificationAttempt[] = [];
    let lastVerified: LastVerifiedPlan | null = null;

    function bindTask(task: PolishActiveTaskSpec): void {
      activeTask = task;
      attempts = [];
      lastVerified = null;
    }

    function unbindTask(): PolishSlotUnbindResult {
      activeTask = null;
      const snapshot = { attempts, lastVerified };
      attempts = [];
      lastVerified = null;
      return snapshot;
    }

    async function verifyFromMcp(): Promise<string> {
      if (shutdown) throw new Error("Polish MCP server is shutting down");
      const bound = activeTask;
      if (!bound) throw new Error(`No active polish task is bound to slot ${index}`);

      const boundAttempts = attempts;
      const planBefore = await Deno.readTextFile(bound.planPath).catch(() => null);
      const result = await activeChecks.track(
        options.verifySemaphore.run(
          () =>
            applyAndVerifyPlan({
              repoRoot: options.repoRoot,
              projectPath: options.projectPath,
              targetPath: bound.targetPath,
              planPath: bound.planPath,
              outputPath: bound.polishedOutputPath,
              renameObfuscatedPrivateMembers: options.renameObfuscatedPrivateMembers,
              signal: options.signal,
            }),
          options.signal,
        ),
      );

      if (activeTask === bound) {
        const planAfter = planBefore !== null ? await Deno.readTextFile(bound.planPath).catch(() => null) : null;
        lastVerified = planBefore !== null && planAfter === planBefore ? { planText: planBefore, result } : null;

        boundAttempts.push({
          attempt: boundAttempts.length + 1,
          timestamp: new Date().toISOString(),
          passed: result.passed,
          appliedRenames: result.appliedRenames.length,
          appliedComments: result.appliedComments,
          validationErrors: result.validationErrors,
          compileErrors: result.compileErrors,
          ilDiffsCount: result.ilDiffs.length,
          ilDiffsSample: result.ilDiffs.slice(0, 10),
          elapsedMs: result.elapsedMs,
        });
      }
      return formatApplyReport(result);
    }

    return {
      index,
      authorization,
      bindTask,
      unbindTask,
      verifyFromMcp,
    };
  });

  const byAuth = new Map(entries.map((e) => [e.authorization, e]));
  const assemblyLabel = options.assembly ?? "the target assembly";

  const http = startAuthenticatedMcpHttpServer({
    entries: byAuth,
    createServer(entry) {
      const server = new McpServer({ name: "polish-verify", version: "0.1.0" });
      server.registerTool(
        "verify_plan",
        {
          title: "Verify polish plan.json",
          description:
            `Applies the slot's plan.json to the target C# file via Roslyn and verifies bit-for-bit IL equivalence across ${assemblyLabel}.`,
          inputSchema: {},
        },
        () =>
          runMcpTool("verify_plan", async () => {
            const text = await entry.verifyFromMcp();
            return { content: [{ type: "text" as const, text }] };
          }),
      );
      return server;
    },
  });

  const slots: PolishMcpSlotHandle[] = entries.map((e) => ({
    index: e.index,
    connection: { url: http.url, headers: { Authorization: e.authorization } },
    bindTask: e.bindTask,
    unbindTask: e.unbindTask,
  }));

  function close(): Promise<void> {
    return shutdown ??= (async () => {
      await http.close();
      await activeChecks.drain();
    })();
  }

  return {
    slots,
    close,
    [Symbol.asyncDispose]: close,
  };
}
