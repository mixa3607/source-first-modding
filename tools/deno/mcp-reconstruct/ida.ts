import { Client } from "@modelcontextprotocol/sdk/client/index.js";
import { StreamableHTTPClientTransport } from "@modelcontextprotocol/sdk/client/streamableHttp.js";
import { type CallToolResult, CallToolResultSchema } from "@modelcontextprotocol/sdk/types.js";
import { Semaphore } from "@std/async/unstable-semaphore";
import { basename, join } from "@std/path";
import { z } from "zod";
import { memoizeAsync } from "../lib/cache.ts";
import { emptyHexRaysHelpers, type HexRaysHelpers, resolveHexRaysHelpers } from "./hexrays.ts";

const databaseLease = z.object({ instance_id: z.string().min(1) });
const pythonResponse = z.object({ result: z.unknown().optional(), stderr: z.string().nullish() });
const nativeText = z.object({ name: z.string(), text: z.string().min(1) });
const nativeDisassembly = z.object({
  name: z.string(),
  text: z.string(),
  nextOffset: z.number().int().nullable(),
  totalInstructions: z.number().int().nonnegative(),
});
const nativeFieldAccess = z.object({
  ownerType: z.string(),
  isArg0: z.boolean(),
  isStatic: z.boolean(),
  offset: z.number().int(),
  size: z.number().int(),
  kind: z.enum(["read", "write", "rw", "ref"]),
  raw: z.boolean(),
  tainted: z.boolean(),
  isZeroWrite: z.boolean().default(false),
});
const nativeFloatConst = z.object({
  value: z.number(),
  bits: z.string(),
  nbytes: z.number().int(),
  source: z.string(),
});
const nativeMethod = z.object({
  address: z.number().int(),
  name: z.string().min(1),
  size: z.number().int().nonnegative(),
  callees: z.array(z.string()),
  stringIds: z.array(z.number().int()),
  arg0Type: z.string().default(""),
  fieldAccesses: z.array(nativeFieldAccess).default([]),
  floatConstants: z.array(nativeFloatConst).default([]),
  catchCount: z.number().int().nonnegative().default(0),
  missing: z.boolean().optional(),
  ctreeError: z.string().optional(),
});

const detectedHelpersSchema = z.object({
  metadataInit: z.string().regex(/^[A-Za-z_][A-Za-z0-9_]*$/).nullable(),
  nullReference: z.string().regex(/^[A-Za-z_][A-Za-z0-9_]*$/).nullable(),
  indexOutOfRange: z.string().regex(/^[A-Za-z_][A-Za-z0-9_]*$/).nullable(),
  gcWriteBarrierGlobals: z.array(z.number().int().positive()),
  gcWriteBarriersSeen: z.number().int().nonnegative().default(0),
});

export type NativeFieldAccess = z.infer<typeof nativeFieldAccess>;
export type NativeFloatConst = z.infer<typeof nativeFloatConst>;

const closeWaitMs = 5_000;
const closeTimeoutMs = 15_000;

const scriptsDir = join(import.meta.dirname!, "scripts");
const loadIdaScript = memoizeAsync(
  (fileName: string) => Deno.readTextFile(join(scriptsDir, fileName)),
  (fileName) => fileName,
);

async function buildIdaScript(fileName: string, params: Record<string, unknown>): Promise<string> {
  const source = await loadIdaScript(fileName);
  const preamble = `import json as _sfm_json\nPARAMS = _sfm_json.loads(${JSON.stringify(JSON.stringify(params))})\n`;
  return preamble + source;
}

export type IdaSession = Awaited<ReturnType<typeof openIdaSession>>;

export interface OpenIdaSessionOptions {
  configuredHelpers?: HexRaysHelpers;
  log?: (level: "info" | "warn", message: string) => void;
}

export async function openIdaSession(
  url: URL,
  source: string,
  workDir: string,
  image: { base: number; end: number },
  options: OpenIdaSessionOptions = {},
) {
  await using startup = new AsyncDisposableStack();
  const client = new Client({ name: "sfm-reconstruction-ida", version: "1" });
  startup.defer(async () => {
    try {
      await client.close();
    } catch {
      // Best-effort client cleanup so disposal errors do not mask earlier failures.
    }
  });
  const semaphore = new Semaphore(1);
  let instanceId: string;

  async function serial<T>(task: () => Promise<T>): Promise<T> {
    using _permit = await semaphore.acquire();
    return await task();
  }

  try {
    await client.connect(new StreamableHTTPClientTransport(url), { timeout: 15_000 });
    const path = join(workDir, basename(source));
    await Deno.copyFile(source, path);
    const result = await call(client, "open_database", { path, set_current: false }, 180_000);
    instanceId = databaseLease.parse(result).instance_id;
    startup.defer(async () => {
      const permit = await tryAcquire(semaphore, closeWaitMs);
      try {
        await call(client, "close_database", { instance_id: instanceId }, closeTimeoutMs);
      } finally {
        permit?.[Symbol.dispose]();
      }
    });
    await run("def run(db): return True", z.literal(true), 15);
  } catch (error) {
    throw new Error(`Could not open the reconstruction IDA session at ${url}: ${error}`, { cause: error });
  }

  function run<T>(code: string, schema: z.ZodType<T>, seconds: number): Promise<T> {
    return serial(async () => {
      const response = await call(client, "execute_python", {
        instance_id: instanceId,
        code,
        timeout: seconds,
      }, (seconds + 30) * 1000);
      const { result, stderr } = pythonResponse.parse(response);
      if (
        stderr && (/Traceback \(most recent call last\):/.test(stderr) || /^[A-Za-z_][A-Za-z0-9_]*Error:/m.test(stderr))
      ) {
        throw new Error(`IDA Python failed: ${stderr.trim()}`);
      }
      return schema.parse(result);
    });
  }

  const configuredHelpers = options.configuredHelpers ?? emptyHexRaysHelpers;
  const log = options.log ?? ((level, message) => console.error(`mcp-reconstruct ${level.toUpperCase()} ${message}`));
  let detectedHelpers: HexRaysHelpers = emptyHexRaysHelpers;
  let gcWriteBarriersPresent: boolean | undefined;
  try {
    const detectScript = await buildIdaScript("detect_helpers.py", {
      imageBase: image.base,
      imageEnd: image.end,
    });
    const detected = await run(detectScript, detectedHelpersSchema, 60);
    detectedHelpers = {
      metadataInit: detected.metadataInit,
      nullReference: detected.nullReference,
      indexOutOfRange: detected.indexOutOfRange,
      gcWriteBarrierGlobals: detected.gcWriteBarrierGlobals,
    };
    gcWriteBarriersPresent = detected.gcWriteBarriersSeen > 0;
  } catch (error) {
    log("warn", `Hex-Rays helper auto-detection failed (${String(error)}); falling back to configured values`);
  }

  const resolvedHelpers = resolveHexRaysHelpers(configuredHelpers, detectedHelpers, { gcWriteBarriersPresent });
  for (const entry of resolvedHelpers.logs) {
    log(entry.level, entry.message);
  }
  let hexraysHelpers = resolvedHelpers.helpers;

  const helperRenames: { field: "nullReference" | "indexOutOfRange"; oldName: string; newName: string }[] = [];
  if (hexraysHelpers.nullReference) {
    helperRenames.push({
      field: "nullReference",
      oldName: hexraysHelpers.nullReference,
      newName: "il2cpp_throw_null_ref",
    });
  }
  if (hexraysHelpers.indexOutOfRange) {
    helperRenames.push({
      field: "indexOutOfRange",
      oldName: hexraysHelpers.indexOutOfRange,
      newName: "il2cpp_throw_index_out_of_range",
    });
  }
  if (helperRenames.length > 0) {
    try {
      const renamed = await run(
        `
def run(db):
    import ida_name, idc
    renamed = {}
    for item in ${JSON.stringify(helperRenames)}:
        old_name = item["oldName"]
        new_name = item["newName"]
        ea = idc.get_name_ea_simple(old_name)
        if ea == idc.BADADDR:
            continue
        actual_name = new_name
        if old_name != new_name and not ida_name.set_name(ea, new_name, ida_name.SN_NOWARN):
            actual_name = old_name
        idc.SetType(ea, f"void __noreturn {actual_name}(void);")
        renamed[item["field"]] = actual_name
    return renamed
`,
        z.record(z.enum(["nullReference", "indexOutOfRange"]), z.string()),
        15,
      );
      hexraysHelpers = {
        ...hexraysHelpers,
        ...(renamed.nullReference ? { nullReference: renamed.nullReference } : {}),
        ...(renamed.indexOutOfRange ? { indexOutOfRange: renamed.indexOutOfRange } : {}),
      };
    } catch (error) {
      log("warn", `Failed to annotate throw helpers in IDA (${String(error)})`);
    }
  }

  const decompile = memoizeAsync(
    (address: number) =>
      run(
        `
def run(db):
    import ida_funcs
    ea = ${address}
    func = db.functions.get_at(ea)
    if not func and ida_funcs.add_func(ea):
        func = db.functions.get_at(ea)
    name = db.functions.get_name(func) if func else None
    return {"name": name or hex(ea), "text": "\\n".join(db.pseudocode.get_text(ea))}
`,
        nativeText,
        60,
      ),
    (address) => String(address),
  );

  const disassemble = memoizeAsync(
    (address: number, offset: number, limit: number) =>
      run(
        `
def run(db):
    import ida_funcs, idc
    ea = ${address}
    func = db.functions.get_at(ea)
    if not func and ida_funcs.add_func(ea):
        func = db.functions.get_at(ea)
    if not func:
        raise ValueError("No IDA function at " + hex(ea))
    insns = list(db.functions.get_instructions(func))
    end = ${offset + limit}
    text = [f"{i.ea:x}: {idc.generate_disasm_line(i.ea, 0)}" for i in insns[${offset}:end]]
    return {"name": db.functions.get_name(func) or hex(ea), "text": "\\n".join(text),
            "nextOffset": end if end < len(insns) else None, "totalInstructions": len(insns)}
`,
        nativeDisassembly,
        60,
      ),
    (address, offset, limit) => `${address}:${offset}:${limit}`,
  );

  async function collectFacts(addresses: number[]) {
    const collectScript = await buildIdaScript("collect_facts.py", {
      imageBase: image.base,
      imageEnd: image.end,
      addresses,
      gcWriteBarrierGlobals: [...hexraysHelpers.gcWriteBarrierGlobals],
    });
    const rows = await run(collectScript, z.array(nativeMethod).length(addresses.length), 180);
    return rows.map(({ ctreeError, ...method }) => {
      if (ctreeError) {
        log("warn", `Hex-Rays ctree extraction failed for ${method.name}: ${ctreeError}`);
      }
      return method;
    });
  }

  const lease = startup.move();
  return {
    hexraysHelpers,
    decompile,
    disassemble,
    collectFacts,
    [Symbol.asyncDispose]: () => lease.disposeAsync(),
  };
}

async function tryAcquire(semaphore: Semaphore, timeoutMs: number): Promise<Disposable | null> {
  let timedOut = false;
  let timer: ReturnType<typeof setTimeout> | undefined;
  const acquired = semaphore.acquire().then((permit) => {
    if (timedOut) {
      permit[Symbol.dispose]();
      return null;
    }
    return permit;
  });
  try {
    return await Promise.race([
      acquired,
      new Promise<null>((resolve) => {
        timer = setTimeout(() => {
          timedOut = true;
          resolve(null);
        }, timeoutMs);
      }),
    ]);
  } finally {
    if (timer !== undefined) clearTimeout(timer);
  }
}

async function call(client: Client, name: string, args: Record<string, unknown>, timeout: number): Promise<unknown> {
  const response = await client.callTool({ name, arguments: args }, CallToolResultSchema, {
    timeout,
  }) as CallToolResult;
  const text: string | undefined = response.content.find((item: { type: string }) => item.type === "text")?.text;
  if (response.isError) {
    throw new Error(`IDA ${name} failed: ${text ?? JSON.stringify(response.structuredContent)}`);
  }
  if (response.structuredContent) return response.structuredContent;
  if (text) return JSON.parse(text);
  throw new Error(`IDA ${name} returned no data`);
}
