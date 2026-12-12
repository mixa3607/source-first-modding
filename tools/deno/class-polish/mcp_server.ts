import { McpServer } from "@modelcontextprotocol/sdk/server/mcp.js";
import {
  WebStandardStreamableHTTPServerTransport,
} from "@modelcontextprotocol/sdk/server/webStandardStreamableHttp.js";
import { formatError } from "../lib/cli.ts";
import type { Semaphore } from "../lib/concurrency.ts";
import type { McpConnection } from "../lib/opencode.ts";
import { applyAndVerifyPlan, type ApplyResult, formatApplyReport } from "./sfm_polish.ts";

const mcpPath = "/mcp";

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

export interface PolishMcpSlotHandle {
  index: number;
  connection: McpConnection;
  bindTask: (task: PolishActiveTaskSpec) => void;
  unbindTask: () => VerificationAttempt[];
}

export function startPolishMcpServer(options: {
  sfmToolsDll: string;
  projectPath: string;
  assembly?: string;
  forbidNonPrivateParams: boolean;
  slotCount: number;
  verifySemaphore: Semaphore;
  signal?: AbortSignal;
}) {
  const activeChecks = new Set<Promise<unknown>>();
  let shutdown = false;

  const entries = Array.from({ length: options.slotCount }, (_, index) => {
    const token = crypto.randomUUID();
    const authorization = `Bearer ${token}`;
    let activeTask: PolishActiveTaskSpec | null = null;
    let attempts: VerificationAttempt[] = [];

    function bindTask(task: PolishActiveTaskSpec): void {
      activeTask = task;
      attempts = [];
    }

    function unbindTask(): VerificationAttempt[] {
      activeTask = null;
      const snapshot = attempts;
      attempts = [];
      return snapshot;
    }

    async function verifyFromMcp(): Promise<string> {
      if (shutdown) throw new Error("Polish MCP server is shutting down");
      const bound = activeTask;
      if (!bound) throw new Error(`No active polish task is bound to slot ${index}`);

      const boundAttempts = attempts;
      const pending = options.verifySemaphore.run(
        () =>
          applyAndVerifyPlan({
            sfmToolsDll: options.sfmToolsDll,
            projectPath: options.projectPath,
            targetPath: bound.targetPath,
            planPath: bound.planPath,
            outputPath: bound.polishedOutputPath,
            forbidNonPrivateParams: options.forbidNonPrivateParams,
            signal: options.signal,
          }),
        options.signal,
      );
      activeChecks.add(pending);
      let result: ApplyResult;
      try {
        result = await pending;
      } finally {
        activeChecks.delete(pending);
      }

      if (activeTask === bound) {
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

  const http = Deno.serve({ hostname: "127.0.0.1", port: 0, onListen() {} }, async (request) => {
    if (new URL(request.url).pathname !== mcpPath) return new Response("Not found", { status: 404 });
    const authorization = request.headers.get("authorization");
    const entry = authorization && byAuth.get(authorization);
    if (!entry) return new Response("Not found", { status: 404 });
    if (request.method !== "POST") return new Response(null, { status: 405, headers: { Allow: "POST" } });

    const server = new McpServer({ name: "polish-verify", version: "0.1.0" });
    const assemblyLabel = options.assembly ?? "the target assembly";
    server.registerTool(
      "verify_plan",
      {
        title: "Verify polish plan.json",
        description:
          `Applies the slot's plan.json to the target C# file via Roslyn and verifies bit-for-bit IL equivalence across ${assemblyLabel}.`,
        inputSchema: {},
      },
      async () => {
        try {
          const text = await entry.verifyFromMcp();
          return { content: [{ type: "text", text }] };
        } catch (error) {
          return {
            isError: true,
            content: [{ type: "text", text: `verify_plan failed: ${formatError(error)}` }],
          };
        }
      },
    );

    try {
      const transport = new WebStandardStreamableHTTPServerTransport({ enableJsonResponse: true });
      await server.connect(transport);
      return await transport.handleRequest(request);
    } finally {
      await server.close();
    }
  });

  const url = `http://${http.addr.hostname}:${http.addr.port}${mcpPath}`;
  const slots: PolishMcpSlotHandle[] = entries.map((e) => ({
    index: e.index,
    connection: { url, headers: { Authorization: e.authorization } },
    bindTask: e.bindTask,
    unbindTask: e.unbindTask,
  }));

  async function close(): Promise<void> {
    if (shutdown) return;
    shutdown = true;
    await http.shutdown();
    await Promise.allSettled(activeChecks);
  }

  return {
    slots,
    close,
    [Symbol.asyncDispose]: close,
  };
}
