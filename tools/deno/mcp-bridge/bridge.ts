import { Client } from "@modelcontextprotocol/sdk/client/index.js";
import { StreamableHTTPClientTransport } from "@modelcontextprotocol/sdk/client/streamableHttp.js";
import { Server } from "@modelcontextprotocol/sdk/server/index.js";
import { StdioServerTransport } from "@modelcontextprotocol/sdk/server/stdio.js";
import {
  type CallToolRequest,
  CallToolRequestSchema,
  type CallToolResult,
  ListToolsRequestSchema,
  type ListToolsResult,
  ListToolsResultSchema,
} from "@modelcontextprotocol/sdk/types.js";
import type { Logger } from "@std/log";
import { isAbsolute, resolve } from "@std/path";
import { z } from "zod";
import { runMcpTool } from "../lib/mcp.ts";
import { writeTextAtomic } from "../lib/paths.ts";
import { runSfmToolsJson } from "../lib/sfm_tools.ts";
import type { BridgeConfig } from "./config.ts";

const compileEvalResultSchema = z.object({
  ok: z.boolean(),
  assemblyName: z.string().nullable(),
  entryType: z.string().nullable(),
  entryMethod: z.string().nullable(),
  assemblyBase64: z.string().nullable(),
  pdbBase64: z.string().nullable(),
  diagnostics: z.array(z.string()),
});

async function prepareToolCall(
  config: BridgeConfig,
  params: CallToolRequest["params"],
): Promise<{ forwardedParams: CallToolRequest["params"] } | { earlyResult: CallToolResult }> {
  if (!config.compileEvalTool || params.name !== config.compileEvalTool) {
    return { forwardedParams: params };
  }

  const rawArgs = (params.arguments ?? {}) as Record<string, unknown>;
  if (typeof rawArgs.assembly_base64 === "string" && rawArgs.assembly_base64.length > 0) {
    return { forwardedParams: params };
  }

  const fileArg = typeof rawArgs.file === "string" && rawArgs.file.trim().length > 0 ? rawArgs.file.trim() : undefined;
  const codeArg = typeof rawArgs.code === "string" && rawArgs.code.trim().length > 0 ? rawArgs.code : undefined;

  if (!fileArg && !codeArg) {
    return {
      earlyResult: {
        isError: true,
        content: [{ type: "text", text: "Provide either 'code' (inline C# source) or 'file' (path to a .cs script)." }],
      },
    };
  }

  let tempFile: string | undefined;
  try {
    let scriptPath: string;
    if (fileArg) {
      scriptPath = isAbsolute(fileArg) ? fileArg : resolve(config.repoRoot, fileArg);
    } else {
      tempFile = await Deno.makeTempFile({ prefix: "sfm-eval-", suffix: ".cs" });
      await Deno.writeTextFile(tempFile, codeArg!);
      scriptPath = tempFile;
    }

    const compiled = await runSfmToolsJson({
      repoRoot: config.repoRoot,
      args: ["profile", "compile-eval", "--file", scriptPath, "--repo-root", config.repoRoot],
      schema: compileEvalResultSchema,
      timeoutMs: config.timeouts.callMs,
      label: "Sfm.Tools profile compile-eval",
    });

    if (!compiled.data.ok || !compiled.data.assemblyBase64 || !compiled.data.entryType || !compiled.data.entryMethod) {
      const details = compiled.data.diagnostics.length > 0
        ? compiled.data.diagnostics.join("\n")
        : "Compilation failed without diagnostics.";
      return {
        earlyResult: {
          isError: true,
          content: [{ type: "text", text: `C# compilation failed:\n${details}` }],
        },
      };
    }

    return {
      forwardedParams: {
        ...params,
        arguments: {
          assembly_base64: compiled.data.assemblyBase64,
          pdb_base64: compiled.data.pdbBase64 ?? undefined,
          entry_type: compiled.data.entryType,
          entry_method: compiled.data.entryMethod,
          source_file: fileArg ? scriptPath : undefined,
        },
      },
    };
  } finally {
    if (tempFile) {
      try {
        await Deno.remove(tempFile);
      } catch {
        // Ignore temp cleanup failure.
      }
    }
  }
}

async function upstream<T>(config: BridgeConfig, action: (client: Client) => Promise<T>): Promise<T> {
  const client = new Client({ name: "game-mcp-bridge", version: "1" });
  const transport = new StreamableHTTPClientTransport(new URL(config.upstreamUrl));
  let timer: ReturnType<typeof setTimeout> | undefined;
  try {
    await Promise.race([
      client.connect(transport, { timeout: config.timeouts.connectMs }),
      new Promise<never>((_, reject) => {
        timer = setTimeout(
          () => reject(new Error("Game MCP connection timed out")),
          config.timeouts.connectMs,
        );
      }),
    ]).catch((error) => {
      throw new Error(
        `Game MCP connection failed: ${error}. The game's MCP server may still be starting; retry after initialization finishes.`,
      );
    });
    return await action(client);
  } finally {
    clearTimeout(timer);
    try {
      await client.close();
    } catch {
      // Never mask the primary upstream error on teardown.
    }
  }
}

/** Fetches the game's tool catalog and atomically replaces the configured cache file. */
export async function refreshCatalog(config: BridgeConfig): Promise<ListToolsResult> {
  const catalog = await upstream<ListToolsResult>(
    config,
    (client) => client.listTools(undefined, { timeout: config.timeouts.listMs }),
  );
  if (catalog.tools.length === 0) {
    throw new Error("Upstream MCP returned an empty tool catalog; refusing to overwrite cached catalog.");
  }
  await writeTextAtomic(config.cachePath, JSON.stringify(catalog, null, 2) + "\n", { ensureParent: true });
  return catalog;
}

/**
 * Serves the cached or freshly refreshed catalog over stdio until the transport closes or `signal` aborts.
 * Startup refreshes the catalog once and falls back to the cache on failure; tool calls always open a new
 * upstream connection and are never replayed.
 */
export async function runBridge(config: BridgeConfig, logger: Logger, signal?: AbortSignal): Promise<void> {
  let catalog: ListToolsResult;
  try {
    catalog = await refreshCatalog(config);
  } catch (error) {
    logger.warn(`Game catalog refresh failed; using ${config.cachePath}: ${String(error)}`);
    catalog = ListToolsResultSchema.parse(JSON.parse(await Deno.readTextFile(config.cachePath)));
  }

  const server = new Server({ name: "game-mcp-bridge", version: "1" }, { capabilities: { tools: {} } });
  server.setRequestHandler(ListToolsRequestSchema, () => catalog);
  server.setRequestHandler(CallToolRequestSchema, (request: CallToolRequest) =>
    runMcpTool("call_tool", async () => {
      const prepared = await prepareToolCall(config, request.params);
      if ("earlyResult" in prepared) {
        return prepared.earlyResult;
      }
      return await upstream(
        config,
        (client) => client.callTool(prepared.forwardedParams, undefined, { timeout: config.timeouts.callMs }),
      );
    }));

  const transport = new StdioServerTransport();
  const done = Promise.withResolvers<void>();
  transport.onclose = () => done.resolve();
  server.onclose = () => done.resolve();

  const onAbort = () => {
    done.resolve();
  };
  if (signal?.aborted) {
    return;
  }
  signal?.addEventListener("abort", onAbort, { once: true });
  try {
    await server.connect(transport);
    await done.promise;
  } finally {
    signal?.removeEventListener("abort", onAbort);
    try {
      await server.close();
    } catch {
      // Ignore teardown errors when stdin is already closed.
    }
  }
}
