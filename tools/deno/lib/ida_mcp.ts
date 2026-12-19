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

export function wrapIdaPythonCode(code: string): string {
  return [
    "def run(db):",
    "    import ast, traceback",
    "    _ns = globals()",
    "    _ns.pop('run', None)",
    `    _src = ${JSON.stringify(code)}`,
    "    try:",
    "        _tree = ast.parse(_src, '<sfm>', 'exec')",
    "        _last = None",
    "        if _tree.body and isinstance(_tree.body[-1], ast.Expr):",
    "            _last = ast.Expression(_tree.body.pop().value)",
    "            ast.fix_missing_locations(_last)",
    "        if _tree.body:",
    "            exec(compile(_tree, '<sfm>', 'exec'), _ns)",
    "        if _last is not None:",
    "            _val = eval(compile(_last, '<sfm>', 'eval'), _ns)",
    "        elif callable(_ns.get('run')):",
    "            _fn = _ns.pop('run')",
    "            _val = _fn(db)",
    "        else:",
    "            _val = None",
    "        return {'__sfm_ok__': True, 'value': _val}",
    "    except BaseException:",
    "        _ns.pop('run', None)",
    "        return {'__sfm_ok__': False, 'error': traceback.format_exc()}",
  ].join("\n");
}

export function unwrapIdaPythonResponse(parsed: IdaPythonResponse): IdaPythonResponse {
  const res = parsed.result;
  if (typeof res === "object" && res !== null && "__sfm_ok__" in res) {
    const envelope = res as { __sfm_ok__: boolean; value?: unknown; error?: unknown };
    if (!envelope.__sfm_ok__) {
      const detail = typeof envelope.error === "string" ? envelope.error.trim() : String(envelope.error);
      throw new Error(`IDA Python failed: ${detail}`);
    }
    return { ...parsed, result: envelope.value };
  }
  return parsed;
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
      code: wrapIdaPythonCode(code),
      timeout: timeoutSeconds,
    },
    httpTimeoutMs,
    { signal },
  );
  return unwrapIdaPythonResponse(idaPythonResponseSchema.parse(response));
}
