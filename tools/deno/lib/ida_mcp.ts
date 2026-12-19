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
}).refine(
  (value) => value.result !== undefined || value.stdout !== undefined || value.stderr !== undefined,
  "IDA execute_python response missing expected result/stdout/stderr fields",
);

export type IdaPythonResponse = z.infer<typeof idaPythonResponseSchema>;

export interface IdaCallOptions {
  signal?: AbortSignal;
  allowRawText?: boolean;
}

export function hasIdaPythonError(stderr: string | null | undefined): boolean {
  return Boolean(
    stderr && (/Traceback \(most recent call last\):/.test(stderr) || /^[A-Za-z_][A-Za-z0-9_]*Error:/m.test(stderr)),
  );
}

export async function connectIdaMcpClient(
  url: URL,
  clientInfo: { name: string; version: string },
  timeoutMs = 15_000,
  signal?: AbortSignal,
): Promise<Client> {
  const client = new Client(clientInfo);
  await client.connect(new StreamableHTTPClientTransport(url), { timeout: timeoutMs, signal });
  return client;
}

export async function closeIdaMcpClient(client: Client): Promise<void> {
  try {
    await client.close();
  } catch {
    // Best-effort client cleanup so disposal errors do not mask earlier failures.
  }
}

export function parseIdaToolResult(name: string, response: CallToolResult, allowRawText = false): unknown {
  const text: string | undefined = response.content.find((item: { type: string }) => item.type === "text")?.text;
  if (response.isError) {
    throw new Error(`IDA ${name} failed: ${text ?? JSON.stringify(response.structuredContent)}`);
  }
  if (response.structuredContent !== undefined) return response.structuredContent;
  if (text !== undefined) {
    try {
      return JSON.parse(text);
    } catch (error) {
      if (allowRawText && text.trim().length > 0) {
        return { text };
      }
      throw new Error(`IDA ${name} returned non-JSON text: ${text.slice(0, 400)}`, { cause: error });
    }
  }
  throw new Error(`IDA ${name} returned no data`);
}

export async function callIdaTool(
  client: Client,
  name: string,
  args: Record<string, unknown>,
  timeoutMs: number,
  options: IdaCallOptions = {},
): Promise<unknown> {
  const response = await client.callTool({ name, arguments: args }, CallToolResultSchema, {
    timeout: timeoutMs,
    signal: options.signal,
  }) as CallToolResult;
  return parseIdaToolResult(name, response, options.allowRawText ?? false);
}

export async function executeIdaPython(
  client: Client,
  instanceId: string,
  code: string,
  timeoutSeconds: number,
  httpTimeoutMs: number,
  signal?: AbortSignal,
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
    { signal },
  );
  const parsed = idaPythonResponseSchema.parse(response);
  if (hasIdaPythonError(parsed.stderr)) {
    throw new Error(`IDA Python failed: ${parsed.stderr!.trim()}`);
  }
  return parsed;
}
