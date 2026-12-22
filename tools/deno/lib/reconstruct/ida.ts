import { basename, join } from "@std/path";
import { z } from "zod";
import { memoizeAsync } from "../cache.ts";
import { Semaphore } from "../concurrency.ts";
import {
  callIdaTool,
  closeIdaMcpClient,
  connectIdaMcpClient,
  executeIdaPython,
  idaDatabaseLeaseSchema,
} from "../ida_mcp.ts";
import type { ReconstructLogger } from "./backend.ts";
import { emptyHexRaysHelpers, type HexRaysHelpers, resolveHexRaysHelpers } from "./hexrays.ts";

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

const renamedThrowHelpersSchema = z.object({
  nullReference: z.string().optional(),
  indexOutOfRange: z.string().optional(),
});

const idbIntegritySchema = z.object({
  ok: z.boolean(),
  rootFilename: z.string(),
  checked: z.number().int().nonnegative(),
  issues: z.array(z.string()),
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

const hexraysPackageModules = [
  "__init__.py",
  "ast_utils.py",
  "constants.py",
  "ctree_passes.py",
  "cleaner.py",
] as const;

async function buildHexRaysBootstrapScript(): Promise<string> {
  const sources: Record<string, string> = {};
  for (const fileName of hexraysPackageModules) {
    sources[fileName] = await loadIdaScript(join("hexrays", fileName));
  }
  return `
def run(db):
    import sys, types
    sources = ${JSON.stringify(sources)}
    pkg = types.ModuleType("sfm_hexrays")
    pkg.__path__ = []
    pkg.__package__ = "sfm_hexrays"
    sys.modules["sfm_hexrays"] = pkg
    exec(compile(sources["__init__.py"], "sfm_hexrays/__init__.py", "exec"), pkg.__dict__)
    for fname in ("ast_utils.py", "constants.py", "ctree_passes.py", "cleaner.py"):
        mod_short = fname[:-3]
        mod_full = f"sfm_hexrays.{mod_short}"
        mod = types.ModuleType(mod_full)
        mod.__package__ = "sfm_hexrays"
        mod.__file__ = f"sfm_hexrays/{fname}"
        sys.modules[mod_full] = mod
        setattr(pkg, mod_short, mod)
        exec(compile(sources[fname], mod.__file__, "exec"), mod.__dict__)
    return True
`;
}

async function buildIdaScript(fileName: string, params: Record<string, unknown>): Promise<string> {
  const source = await loadIdaScript(fileName);
  const preamble = `import json as _sfm_json\nPARAMS = _sfm_json.loads(${JSON.stringify(JSON.stringify(params))})\n`;
  return preamble + source;
}

export type IdaSession = Awaited<ReturnType<typeof openIdaSession>>;

export interface OpenIdaSessionOptions {
  configuredHelpers?: HexRaysHelpers;
  logger?: ReconstructLogger;
}

export async function openIdaSession(
  url: URL,
  source: string,
  workDir: string,
  image: { base: number; end: number },
  options: OpenIdaSessionOptions = {},
) {
  await using startup = new AsyncDisposableStack();
  const semaphore = new Semaphore(1);
  const logger = options.logger;
  const maxOpenAttempts = 2;
  let client: Awaited<ReturnType<typeof connectIdaMcpClient>>;
  let instanceId = "";

  try {
    client = await connectIdaMcpClient(url, { name: "sfm-reconstruction-ida", version: "1" }, 15_000);
    startup.defer(() => closeIdaMcpClient(client));
    const verifyScript = await buildIdaScript("verify_idb.py", {
      imageBase: image.base,
      imageEnd: image.end,
      sampleLimit: 20,
    });
    for (let attempt = 1; attempt <= maxOpenAttempts; attempt++) {
      const copyName = attempt === 1 ? basename(source) : `retry-${attempt}-${basename(source)}`;
      const path = join(workDir, copyName);
      await Deno.copyFile(source, path);
      const result = await callIdaTool(client, "open_database", { path, set_current: false }, 180_000);
      const openedId = idaDatabaseLeaseSchema.parse(result).instance_id;
      let integrity: z.infer<typeof idbIntegritySchema>;
      try {
        const { result: raw } = await executeIdaPython(client, openedId, verifyScript, 30, 60_000);
        integrity = idbIntegritySchema.parse(raw);
      } catch (error) {
        await callIdaTool(client, "close_database", { instance_id: openedId }, closeTimeoutMs, {
          allowRawText: true,
        }).catch(() => {});
        await Deno.remove(path).catch(() => {});
        if (attempt < maxOpenAttempts) {
          logger?.warn(
            `IDA database integrity check errored (attempt ${attempt}/${maxOpenAttempts}): ${
              String(error)
            }; retrying with a fresh copy`,
          );
          continue;
        }
        throw error;
      }
      if (integrity.ok) {
        if (integrity.checked === 0) {
          logger?.warn("IDA database integrity check passed header checks but found 0 StringLiteral xrefs to sample.");
        }
        instanceId = openedId;
        break;
      }
      await callIdaTool(client, "close_database", { instance_id: openedId }, closeTimeoutMs, {
        allowRawText: true,
      }).catch(() => {});
      await Deno.remove(path).catch(() => {});
      const detail = integrity.issues.join("; ");
      if (attempt < maxOpenAttempts) {
        logger?.warn(
          `IDA database load failed integrity check (attempt ${attempt}/${maxOpenAttempts}): ${detail}; retrying with a fresh copy`,
        );
        continue;
      }
      throw new Error(`IDA database failed integrity check after ${maxOpenAttempts} attempts: ${detail}`);
    }
    startup.defer(async () => {
      const permit = await semaphore.tryAcquire(closeWaitMs);
      try {
        await callIdaTool(client, "close_database", { instance_id: instanceId }, closeTimeoutMs, {
          allowRawText: true,
        });
      } finally {
        permit?.[Symbol.dispose]();
      }
    });
  } catch (error) {
    throw new Error(`Could not open the reconstruction IDA session at ${url}: ${String(error)}`, { cause: error });
  }

  function run<T>(code: string, schema: z.ZodType<T>, seconds: number): Promise<T> {
    return semaphore.run(async () => {
      const { result } = await executeIdaPython(client, instanceId, code, seconds, (seconds + 30) * 1000);
      return schema.parse(result);
    });
  }

  const configuredHelpers = options.configuredHelpers ?? emptyHexRaysHelpers;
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
    logger?.warn(`Hex-Rays helper auto-detection failed (${String(error)}); falling back to configured values`);
  }

  const resolvedHelpers = resolveHexRaysHelpers(configuredHelpers, detectedHelpers, { gcWriteBarriersPresent });
  for (const entry of resolvedHelpers.logs) {
    if (entry.level === "warn") logger?.warn(entry.message);
    else logger?.info(entry.message);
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
        renamedThrowHelpersSchema,
        15,
      );
      hexraysHelpers = {
        ...hexraysHelpers,
        ...(renamed.nullReference ? { nullReference: renamed.nullReference } : {}),
        ...(renamed.indexOutOfRange ? { indexOutOfRange: renamed.indexOutOfRange } : {}),
      };
    } catch (error) {
      logger?.warn(`Failed to annotate throw helpers in IDA (${String(error)})`);
    }
  }

  await run(await buildHexRaysBootstrapScript(), z.literal(true), 15);

  const decompile = memoizeAsync(
    (address: number, raw = false) =>
      raw
        ? run(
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
        )
        : run(
          `
def run(db):
    import sfm_hexrays.cleaner as _cleaner
    return _cleaner.decompile_clean(
        db,
        ${address},
        ${image.base},
        ${image.end},
        ${JSON.stringify(hexraysHelpers)},
    )
`,
          nativeText,
          60,
        ),
    (address, raw = false) => `${address}:${raw ? "raw" : "clean"}`,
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
        logger?.warn(`Hex-Rays ctree extraction failed for ${method.name}: ${ctreeError}`);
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
