import type { McpServer } from "@modelcontextprotocol/sdk/server/mcp.js";
import {
  WebStandardStreamableHTTPServerTransport,
} from "@modelcontextprotocol/sdk/server/webStandardStreamableHttp.js";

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
