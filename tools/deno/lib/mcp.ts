import type { McpServer } from "@modelcontextprotocol/sdk/server/mcp.js";
import {
  WebStandardStreamableHTTPServerTransport,
} from "@modelcontextprotocol/sdk/server/webStandardStreamableHttp.js";
import { formatError } from "./cli.ts";

export interface McpConnection {
  url: string;
  headers: Record<string, string>;
}

export interface AuthenticatedMcpHttpServerOptions<TContext> {
  entries: ReadonlyMap<string, TContext>;
  createServer: (context: TContext) => McpServer | Promise<McpServer>;
  path?: string;
}

export interface AuthenticatedMcpHttpServerHandle {
  url: string;
  close: () => Promise<void>;
  [Symbol.asyncDispose]: () => Promise<void>;
}

export function startAuthenticatedMcpHttpServer<TContext>(
  options: AuthenticatedMcpHttpServerOptions<TContext>,
): AuthenticatedMcpHttpServerHandle {
  const mcpPath = options.path ?? "/mcp";

  const http = Deno.serve({ hostname: "127.0.0.1", port: 0, onListen() {} }, async (request) => {
    if (new URL(request.url).pathname !== mcpPath) return new Response("Not found", { status: 404 });
    const authorization = request.headers.get("authorization");
    const context = authorization ? options.entries.get(authorization) : undefined;
    if (context === undefined) return new Response("Not found", { status: 404 });
    if (request.method !== "POST") return new Response(null, { status: 405, headers: { Allow: "POST" } });

    const server = await options.createServer(context);
    try {
      const transport = new WebStandardStreamableHTTPServerTransport({ enableJsonResponse: true });
      await server.connect(transport);
      return await transport.handleRequest(request);
    } finally {
      await server.close();
    }
  });

  const url = `http://${http.addr.hostname}:${http.addr.port}${mcpPath}`;
  let closed: Promise<void> | undefined;
  const close = (): Promise<void> => closed ??= http.shutdown();

  return {
    url,
    close,
    [Symbol.asyncDispose]: close,
  };
}

export type McpToolErrorResult = {
  isError: true;
  content: [{ type: "text"; text: string }];
};

export async function runMcpTool<T>(
  name: string,
  fn: () => Promise<T>,
): Promise<T | McpToolErrorResult> {
  try {
    return await fn();
  } catch (error) {
    return {
      isError: true,
      content: [{ type: "text", text: `${name} failed: ${formatError(error)}` }],
    };
  }
}

export class ActiveTaskTracker {
  readonly #active = new Set<Promise<unknown>>();

  async track<T>(promise: Promise<T>): Promise<T> {
    this.#active.add(promise);
    try {
      return await promise;
    } finally {
      this.#active.delete(promise);
    }
  }

  async drain(): Promise<void> {
    await Promise.allSettled(this.#active);
  }
}
