import { Client } from "@modelcontextprotocol/sdk/client/index.js";
import { StreamableHTTPClientTransport } from "@modelcontextprotocol/sdk/client/streamableHttp.js";
import { Server } from "@modelcontextprotocol/sdk/server/index.js";
import { StdioServerTransport } from "@modelcontextprotocol/sdk/server/stdio.js";
import {
  type CallToolRequest,
  CallToolRequestSchema,
  ListToolsRequestSchema,
  type ListToolsResult,
  ListToolsResultSchema,
} from "@modelcontextprotocol/sdk/types.js";
import { ensureDir } from "@std/fs/ensure-dir";
import type { Logger } from "@std/log";
import { dirname } from "@std/path";
import type { BridgeConfig } from "./config.ts";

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
  await ensureDir(dirname(config.cachePath));
  const temporaryPath = `${config.cachePath}.${crypto.randomUUID()}.tmp`;
  try {
    await Deno.writeTextFile(temporaryPath, JSON.stringify(catalog, null, 2) + "\n");
    await Deno.rename(temporaryPath, config.cachePath);
  } catch (error) {
    try {
      await Deno.remove(temporaryPath);
    } catch {
      // Ignore cleanup failure when preserving the primary write/rename error.
    }
    throw error;
  }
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
    logger.warn(`Game catalog refresh failed; using ${config.cachePath}: ${error}`);
    catalog = ListToolsResultSchema.parse(JSON.parse(await Deno.readTextFile(config.cachePath)));
  }

  const server = new Server({ name: "game-mcp-bridge", version: "1" }, { capabilities: { tools: {} } });
  server.setRequestHandler(ListToolsRequestSchema, () => catalog);
  server.setRequestHandler(CallToolRequestSchema, async (request: CallToolRequest) => {
    try {
      return await upstream(
        config,
        (client) => client.callTool(request.params, undefined, { timeout: config.timeouts.callMs }),
      );
    } catch (error) {
      return { isError: true, content: [{ type: "text", text: String(error) }] };
    }
  });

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
