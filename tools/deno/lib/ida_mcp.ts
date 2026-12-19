import { Client } from "@modelcontextprotocol/sdk/client/index.js";
import { StreamableHTTPClientTransport } from "@modelcontextprotocol/sdk/client/streamableHttp.js";
import { type CallToolResult, CallToolResultSchema } from "@modelcontextprotocol/sdk/types.js";
import { z } from "zod";

export const idaDatabaseLeaseSchema = z.object({
  instance_id: z.string().min(1),
  backend: z.string().optional(),
});

export const idaPythonResponseSchema = z.object({
  result: z.unknown().optional(),
  stdout: z.string().nullish(),
  stderr: z.string().nullish(),
});

export type IdaPythonResponse = z.infer<typeof idaPythonResponseSchema>;

export function hasIdaPythonError(stderr: string | null | undefined): boolean {
  return Boolean(
    stderr && (/Traceback \(most recent call last\):/.test(stderr) || /^[A-Za-z_][A-Za-z0-9_]*Error:/m.test(stderr)),
  );
}

export async function connectIdaMcpClient(
  url: URL,
  clientInfo: { name: string; version: string },
  timeoutMs = 15_000,
): Promise<Client> {
  const client = new Client(clientInfo);
  await client.connect(new StreamableHTTPClientTransport(url), { timeout: timeoutMs });
  return client;
}

export async function callIdaTool(
  client: Client,
  name: string,
  args: Record<string, unknown>,
  timeoutMs: number,
): Promise<unknown> {
  const response = await client.callTool({ name, arguments: args }, CallToolResultSchema, {
    timeout: timeoutMs,
  }) as CallToolResult;
  const text: string | undefined = response.content.find((item: { type: string }) => item.type === "text")?.text;
  if (response.isError) {
    throw new Error(`IDA ${name} failed: ${text ?? JSON.stringify(response.structuredContent)}`);
  }
  if (response.structuredContent !== undefined) return response.structuredContent;
  if (text !== undefined) {
    try {
      return JSON.parse(text);
    } catch {
      return { text };
    }
  }
  throw new Error(`IDA ${name} returned no data`);
}

export async function executeIdaPython(
  client: Client,
  instanceId: string,
  code: string,
  timeoutSeconds: number,
  httpTimeoutMs: number,
): Promise<IdaPythonResponse> {
  const response = await callIdaTool(
    client,
    "execute_python",
    {
      instance_id: instanceId,
      code,
      timeout: timeoutSeconds,
    },
    httpTimeoutMs,
  );
  const parsed = idaPythonResponseSchema.parse(response);
  if (hasIdaPythonError(parsed.stderr)) {
    throw new Error(`IDA Python failed: ${parsed.stderr!.trim()}`);
  }
  return parsed;
}
