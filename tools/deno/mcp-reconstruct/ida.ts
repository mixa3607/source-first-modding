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
});

const detectedHelpersSchema = z.object({
  metadataInit: z.string().regex(/^[A-Za-z_][A-Za-z0-9_]*$/).nullable(),
  nullReference: z.string().regex(/^[A-Za-z_][A-Za-z0-9_]*$/).nullable(),
  indexOutOfRange: z.string().regex(/^[A-Za-z_][A-Za-z0-9_]*$/).nullable(),
  gcWriteBarrierGlobals: z.array(z.number().int().positive()),
});

export type NativeFieldAccess = z.infer<typeof nativeFieldAccess>;
export type NativeFloatConst = z.infer<typeof nativeFloatConst>;

const closeWaitMs = 5_000;
const closeTimeoutMs = 15_000;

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
      if (stderr && (/Traceback/.test(stderr) || /\b[A-Za-z_]*Error:/.test(stderr))) {
        throw new Error(`IDA Python failed: ${stderr.trim()}`);
      }
      return schema.parse(result);
    });
  }

  const configuredHelpers = options.configuredHelpers ?? emptyHexRaysHelpers;
  const log = options.log ?? ((level, message) => console.error(`mcp-reconstruct ${level.toUpperCase()} ${message}`));
  let detectedHelpers: HexRaysHelpers = emptyHexRaysHelpers;
  try {
    detectedHelpers = await run(
      `
def run(db):
    import collections, re
    import ida_funcs, ida_hexrays, ida_lines, idautils, idc

    IMAGE_BASE = ${image.base}
    IMAGE_END = ${image.end}

    candidates = []
    for ea, name in idautils.Names():
        if "$$" not in name:
            continue
        f = ida_funcs.get_func(ea)
        if not f or f.start_ea != ea:
            continue
        sz = f.end_ea - f.start_ea
        if 250 <= sz <= 2500:
            candidates.append(ea)

    step = max(1, len(candidates) // 80)
    sample = candidates[::step][:80]

    meta_votes = collections.Counter()
    nullref_votes = collections.Counter()
    oob_votes = collections.Counter()
    gc_global_votes = collections.Counter()

    re_byte_guard = re.compile(r"^if\\s*\\(\\s*(byte_[0-9A-Fa-f]+)\\s*==\\s*0\\s*\\)$")
    re_sub_call = re.compile(r"\\b(sub_[0-9A-Fa-f]+)\\s*\\(")
    re_null_if = re.compile(r"^if\\s*\\(\\s*(?:!\\s*[A-Za-z_]\\w*|\\(?[^()]*==\\s*(?:nullptr|0)\\)?)\\s*\\)$")
    re_oob_if = re.compile(r"^if\\s*\\(.*(?:max_length|\\+\\s*24\\b|\\+\\s*0x18\\b).*\\)$")
    re_zero_arg_sub = re.compile(r"^(sub_[0-9A-Fa-f]+)\\s*\\(\\s*\\)\\s*;$")
    re_label = re.compile(r"^LABEL_\\d+:$")
    re_gc_guard = re.compile(r"\\b(dword_[0-9A-Fa-f]+)\\b")
    re_gc_table = re.compile(r"\\b(qword_[0-9A-Fa-f]+)\\s*\\[")

    def next_stmt(lines, start_idx):
        for j in range(start_idx, min(len(lines), start_idx + 4)):
            t = lines[j].strip()
            if not t or t == "{" or re_label.match(t):
                continue
            return t
        return ""

    def is_small_noreturn_helper(name):
        ea = idc.get_name_ea_simple(name)
        if ea == idc.BADADDR:
            return False
        f = ida_funcs.get_func(ea)
        if not f:
            return False
        return (f.end_ea - f.start_ea) <= 64 and bool(f.flags & ida_funcs.FUNC_NORET)

    for ea in sample:
        try:
            cf = ida_hexrays.decompile(ea)
        except Exception:
            continue
        if not cf:
            continue
        lines = [ida_lines.tag_remove(sl.line) for sl in cf.get_pseudocode()]

        for i, raw in enumerate(lines):
            trimmed = raw.strip()

            m = re_byte_guard.match(trimmed)
            if m:
                guard_var = m.group(1)
                window = "\\n".join(lines[i:i + 25])
                if f"{guard_var} = 1;" in window:
                    for sub in set(re_sub_call.findall(window)):
                        meta_votes[sub] += 1
                continue

            if re_oob_if.match(trimmed):
                m3 = re_zero_arg_sub.match(next_stmt(lines, i + 1))
                if m3 and is_small_noreturn_helper(m3.group(1)):
                    oob_votes[m3.group(1)] += 1
                continue

            if re_null_if.match(trimmed) and "cctor_finished" not in trimmed:
                m2 = re_zero_arg_sub.match(next_stmt(lines, i + 1))
                if m2 and is_small_noreturn_helper(m2.group(1)):
                    nullref_votes[m2.group(1)] += 1

            if "_m_prefetchw(" in trimmed:
                ctx_before = "\\n".join(lines[max(0, i - 6):i + 1])
                ctx_after = "\\n".join(lines[i:min(len(lines), i + 10)])
                if "_InterlockedCompareExchange64" in ctx_after:
                    for g in set(re_gc_table.findall(ctx_before)):
                        gc_global_votes[g] += 1
                    for prev_line in lines[max(0, i - 6):i]:
                        pt = prev_line.strip()
                        if ("!= 0" in pt or "== 0" in pt) and ("if" in pt or "=" in pt):
                            for g in set(re_gc_guard.findall(pt)):
                                gc_global_votes[g] += 1

    def pick_top(counter, min_votes=2):
        if not counter:
            return None
        name, count = counter.most_common(1)[0]
        return name if count >= min_votes else None

    gc_addrs = set()
    for name, count in gc_global_votes.items():
        if count < 2:
            continue
        ea = idc.get_name_ea_simple(name)
        if ea != idc.BADADDR and IMAGE_BASE <= int(ea) < IMAGE_END:
            gc_addrs.add(int(ea))

    return {
        "metadataInit": pick_top(meta_votes),
        "nullReference": pick_top(nullref_votes),
        "indexOutOfRange": pick_top(oob_votes),
        "gcWriteBarrierGlobals": sorted(gc_addrs),
    }
`,
      detectedHelpersSchema,
      60,
    );
  } catch (error) {
    log("warn", `Hex-Rays helper auto-detection failed (${String(error)}); falling back to configured values`);
  }

  const resolvedHelpers = resolveHexRaysHelpers(configuredHelpers, detectedHelpers);
  for (const entry of resolvedHelpers.logs) {
    log(entry.level, entry.message);
  }
  const hexraysHelpers = resolvedHelpers.helpers;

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

  function collectFacts(addresses: number[]) {
    return run(
      `
def run(db):
    import ida_bytes, ida_funcs, ida_hexrays, ida_segment, idc, math, struct
    from ida_domain.base import InvalidEAError

    IMAGE_BASE = ${image.base}
    IMAGE_END = ${image.end}
    GC_WRITE_BARRIER_GLOBALS = set(${JSON.stringify([...hexraysHelpers.gcWriteBarrierGlobals])})
    COMPOUND_ASG = {
        ida_hexrays.cot_asgbor, ida_hexrays.cot_asgxor, ida_hexrays.cot_asgband,
        ida_hexrays.cot_asgadd, ida_hexrays.cot_asgsub, ida_hexrays.cot_asgmul,
        ida_hexrays.cot_asgsshr, ida_hexrays.cot_asgushr, ida_hexrays.cot_asgshl,
        ida_hexrays.cot_asgsdiv, ida_hexrays.cot_asgudiv, ida_hexrays.cot_asgsmod,
        ida_hexrays.cot_asgumod,
    }
    INC_DEC = {
        ida_hexrays.cot_preinc, ida_hexrays.cot_postinc,
        ida_hexrays.cot_predec, ida_hexrays.cot_postdec,
    }
    PARTIAL_HELPERS = {
        "__helper__:LODWORD", "__helper__:HIDWORD",
        "__helper__:LOWORD", "__helper__:HIWORD",
        "__helper__:LOBYTE", "__helper__:HIBYTE",
        "__helper__:SLODWORD", "__helper__:SHIDWORD",
        "__helper__:SLOWORD", "__helper__:SHIWORD",
        "__helper__:SLOBYTE", "__helper__:SHIBYTE",
    }
    SIMD_MASKS_32 = {0x80000000, 0x7FFFFFFF, 0xFFFFFFFF, 0x00000000}
    SIMD_MASKS_64 = {0x8000000000000000, 0x7FFFFFFFFFFFFFFF, 0xFFFFFFFFFFFFFFFF, 0}

    def name_at(target):
        if not IMAGE_BASE <= target < IMAGE_END:
            return None
        try:
            return db.names.get_at(target)
        except InvalidEAError:
            return None

    def clean_type_name(t):
        if t is None:
            return ""
        s = str(t).strip()
        for prefix in ("const ", "volatile ", "struct ", "class ", "union "):
            while s.startswith(prefix):
                s = s[len(prefix):].strip()
        while s.endswith("*") or s.endswith(" "):
            s = s[:-1]
        for prefix in ("const ", "volatile ", "struct ", "class ", "union "):
            while s.startswith(prefix):
                s = s[len(prefix):].strip()
        return s

    def pointed_type(t):
        if t is None:
            return None
        return t.get_pointed_object() if t.is_ptr() else None

    def type_size(t):
        if t is None:
            return 0
        sz = t.get_size()
        return int(sz) if sz and 0 < sz < 0x100000 else 0

    def is_object_like_type(tname):
        return (
            tname.endswith("_o")
            or tname.endswith("_Fields")
            or tname.endswith("_StaticFields")
            or tname.endswith("_array")
        )

    def get_call_name(call_expr):
        x = call_expr.x
        while x is not None and x.op == ida_hexrays.cot_cast:
            x = x.x
        if x is None:
            return None
        if x.op == ida_hexrays.cot_helper:
            return "__helper__:" + str(x.helper)
        if x.op == ida_hexrays.cot_obj:
            return idc.get_name(x.obj_ea) or hex(x.obj_ea)
        return None

    def is_zero_rhs(expr):
        cur = expr
        while cur is not None and cur.op == ida_hexrays.cot_cast:
            cur = cur.x
        if cur is None:
            return False
        if cur.op == ida_hexrays.cot_num:
            return int(cur.n._value) == 0
        if cur.op == ida_hexrays.cot_fnum:
            try:
                return float(cur.fpc.fnum.float) == 0.0
            except Exception:
                return False
        return False

    def extract_ctree(ea):
        try:
            cfunc = ida_hexrays.decompile(ea)
        except Exception:
            return "", [], [], 0
        if cfunc is None:
            return "", [], [], 0

        lvars = list(cfunc.lvars)
        arg0_idx = int(cfunc.argidx[0]) if len(cfunc.argidx) > 0 else -1
        arg0_type = clean_type_name(lvars[arg0_idx].type()) if 0 <= arg0_idx < len(lvars) else ""

        assign_counts = {}
        assign_rhs = {}
        tainted_vars = set()

        def is_type_changing_cast(dst_type, rhs_expr):
            if rhs_expr is None:
                return False
            dst_name = clean_type_name(dst_type)
            if rhs_expr.op == ida_hexrays.cot_cast:
                src_name = clean_type_name(rhs_expr.x.type)
                if is_object_like_type(dst_name) and src_name and src_name != dst_name:
                    if is_object_like_type(src_name) or src_name.endswith("_c") or "Il2Cpp" in src_name:
                        return True
                    if src_name in ("__int64", "unsigned __int64", "void", "char", "int"):
                        return True
            return False

        class AliasPass(ida_hexrays.ctree_visitor_t):
            def __init__(self):
                super().__init__(ida_hexrays.CV_FAST)
            def visit_expr(self, e):
                if e.op == ida_hexrays.cot_asg and e.x.op == ida_hexrays.cot_var:
                    idx = int(e.x.v.idx)
                    assign_counts[idx] = assign_counts.get(idx, 0) + 1
                    assign_rhs[idx] = e.y
                    if is_type_changing_cast(e.x.type, e.y):
                        tainted_vars.add(idx)
                return 0
        AliasPass().apply_to(cfunc.body, None)

        if arg0_idx >= 0 and assign_counts.get(arg0_idx, 0) > 0:
            tainted_vars.add(arg0_idx)

        arg0_aliases = {}
        if arg0_idx >= 0:
            arg0_aliases[arg0_idx] = 0

        def eval_alias(expr):
            if expr is None:
                return None
            op = expr.op
            if op == ida_hexrays.cot_var:
                return arg0_aliases.get(int(expr.v.idx))
            if op == ida_hexrays.cot_cast:
                return eval_alias(expr.x)
            if op == ida_hexrays.cot_add:
                if expr.y.op == ida_hexrays.cot_num:
                    base = eval_alias(expr.x)
                    if base is not None:
                        pt = pointed_type(expr.x.type)
                        stride = type_size(pt) if pt is not None else 1
                        return base + int(expr.y.n._value) * (stride if stride > 0 else 1)
                elif expr.x.op == ida_hexrays.cot_num:
                    base = eval_alias(expr.y)
                    if base is not None:
                        pt = pointed_type(expr.y.type)
                        stride = type_size(pt) if pt is not None else 1
                        return base + int(expr.x.n._value) * (stride if stride > 0 else 1)
            if op == ida_hexrays.cot_ref:
                sub = expr.x
                off = 0
                while sub is not None and sub.op == ida_hexrays.cot_memref:
                    off += int(sub.m)
                    sub = sub.x
                if sub is not None and sub.op == ida_hexrays.cot_memptr:
                    base = eval_alias(sub.x)
                    if base is not None:
                        return base + int(sub.m) + off
            return None

        for _ in range(3):
            changed = False
            for idx, rhs in assign_rhs.items():
                if idx in arg0_aliases or assign_counts.get(idx, 0) != 1:
                    continue
                delta = eval_alias(rhs)
                if delta is not None:
                    arg0_aliases[idx] = delta
                    changed = True
            if not changed:
                break

        def check_is_arg0(base_expr):
            cur = base_expr
            while cur is not None and cur.op == ida_hexrays.cot_cast:
                cur = cur.x
            if cur is not None and cur.op == ida_hexrays.cot_var:
                idx = int(cur.v.idx)
                if idx in arg0_aliases:
                    return True, arg0_aliases[idx]
            return False, 0

        def is_base_tainted(base_expr):
            cur = base_expr
            while cur is not None and cur.op == ida_hexrays.cot_cast:
                cur = cur.x
            if cur is not None and cur.op == ida_hexrays.cot_var:
                return int(cur.v.idx) in tainted_vars
            return False

        def resolve_lvalue_chain(e):
            off = 0
            cur = e
            while cur is not None and cur.op == ida_hexrays.cot_memref:
                off += int(cur.m)
                cur = cur.x
            if cur is None:
                return None
            if cur.op == ida_hexrays.cot_memptr:
                off += int(cur.m)
                base = cur.x
                pt = pointed_type(base.type)
                owner = clean_type_name(pt) if pt is not None else clean_type_name(base.type)
                return base, owner, off, False
            if cur.op == ida_hexrays.cot_ptr:
                res = resolve_addr(cur.x)
                if res is None:
                    return None
                return res[0], res[1], res[2] + off, res[3]
            return None

        def resolve_addr(addr):
            if addr is None:
                return None
            op = addr.op
            if op == ida_hexrays.cot_cast:
                return resolve_addr(addr.x)
            if op == ida_hexrays.cot_ref:
                if addr.x.op in (ida_hexrays.cot_memref, ida_hexrays.cot_memptr):
                    return resolve_lvalue_chain(addr.x)
                return None
            if op == ida_hexrays.cot_add:
                if addr.y.op == ida_hexrays.cot_num:
                    res = resolve_addr(addr.x)
                    if res is not None:
                        pt = pointed_type(addr.x.type)
                        stride = type_size(pt) if pt is not None else 1
                        nv = int(addr.y.n._value)
                        if nv >= (1 << 63):
                            nv -= (1 << 64)
                        return res[0], res[1], res[2] + nv * (stride if stride > 0 else 1), True
                elif addr.x.op == ida_hexrays.cot_num:
                    res = resolve_addr(addr.y)
                    if res is not None:
                        pt = pointed_type(addr.y.type)
                        stride = type_size(pt) if pt is not None else 1
                        nv = int(addr.x.n._value)
                        if nv >= (1 << 63):
                            nv -= (1 << 64)
                        return res[0], res[1], res[2] + nv * (stride if stride > 0 else 1), True
                return None
            if op == ida_hexrays.cot_sub:
                if addr.y.op == ida_hexrays.cot_num:
                    res = resolve_addr(addr.x)
                    if res is not None:
                        pt = pointed_type(addr.x.type)
                        stride = type_size(pt) if pt is not None else 1
                        nv = int(addr.y.n._value)
                        if nv >= (1 << 63):
                            nv -= (1 << 64)
                        return res[0], res[1], res[2] - nv * (stride if stride > 0 else 1), True
                return None
            if op == ida_hexrays.cot_var:
                is_a0, _ = check_is_arg0(addr)
                if is_a0:
                    return addr, arg0_type, 0, True
                if addr.type is not None and addr.type.is_ptr():
                    pt = pointed_type(addr.type)
                    owner = clean_type_name(pt) if pt is not None else ""
                    if is_object_like_type(owner):
                        return addr, owner, 0, True
                return None
            if op in (ida_hexrays.cot_memref, ida_hexrays.cot_memptr):
                if addr.type is not None and addr.type.is_ptr():
                    pt = pointed_type(addr.type)
                    owner = clean_type_name(pt) if pt is not None else ""
                    if is_object_like_type(owner):
                        return addr, owner, 0, True
            return None

        def is_consumed_by_outer(visitor, e):
            p = visitor.parent_expr()
            if p is None:
                return False
            if p.op == ida_hexrays.cot_memref and p.x == e:
                return True
            if p.op == ida_hexrays.cot_ref and p.x == e:
                parents = visitor.parents
                cur = p
                for i in range(len(parents) - 2, -1, -1):
                    anc = parents[i]
                    if anc is None or not anc.is_expr():
                        break
                    aex = anc.cexpr
                    if aex.op == ida_hexrays.cot_ptr and aex.x == cur:
                        return True
                    if aex.op in (ida_hexrays.cot_cast, ida_hexrays.cot_add, ida_hexrays.cot_sub):
                        cur = aex
                        continue
                    break
            return False

        def classify_access(visitor, e):
            p = visitor.parent_expr()
            cur = e
            if p is not None and p.op == ida_hexrays.cot_call:
                if get_call_name(p) in PARTIAL_HELPERS:
                    parents = visitor.parents
                    if len(parents) >= 2:
                        gp = parents[len(parents) - 2]
                        if gp is not None and gp.is_expr():
                            cur = p
                            p = gp.cexpr
            if p is None:
                return "read", False
            if p.op == ida_hexrays.cot_asg:
                if p.x == cur:
                    return "write", is_zero_rhs(p.y)
                return "read", False
            if p.op in COMPOUND_ASG:
                return ("rw" if p.x == cur else "read"), False
            if p.op in INC_DEC:
                return "rw", False
            if p.op == ida_hexrays.cot_ref and p.x == cur:
                return "ref", False
            return "read", False

        def is_gc_barrier_expr(expr):
            if expr is None:
                return False
            op = expr.op
            if op == ida_hexrays.cot_obj and int(expr.obj_ea) in GC_WRITE_BARRIER_GLOBALS:
                return True
            if op == ida_hexrays.cot_band and expr.y.op == ida_hexrays.cot_num:
                mv = int(expr.y.n._value)
                if mv == 0x1FFFFF:
                    return True
                if mv == 0x3F and expr.x.op == ida_hexrays.cot_ushr and expr.x.y.op == ida_hexrays.cot_num and int(expr.x.y.n._value) == 12:
                    return True
            if op == ida_hexrays.cot_ushr and expr.y.op == ida_hexrays.cot_num:
                sh = int(expr.y.n._value)
                if sh == 6 and is_gc_barrier_expr(expr.x):
                    return True
                if sh == 12:
                    x = expr.x
                    while x is not None and x.op == ida_hexrays.cot_cast:
                        x = x.x
                    if x is not None and x.op == ida_hexrays.cot_ref:
                        return True
            if op == ida_hexrays.cot_call:
                cname = get_call_name(expr)
                if cname and ("InterlockedCompareExchange" in cname or "prefetchw" in cname or "wbarrier" in cname):
                    return True
            return False

        def inside_gc_barrier(visitor):
            for anc in visitor.parents:
                if anc is None:
                    continue
                if anc.is_expr():
                    aex = anc.cexpr
                    if is_gc_barrier_expr(aex):
                        return True
                    if aex.op in (ida_hexrays.cot_idx, ida_hexrays.cot_add, ida_hexrays.cot_shl):
                        if is_gc_barrier_expr(aex.x) or is_gc_barrier_expr(aex.y):
                            return True
            return False

        field_accesses = []
        float_constants = []

        class V(ida_hexrays.ctree_visitor_t):
            def __init__(self):
                super().__init__(ida_hexrays.CV_PARENTS)
            def visit_expr(self, e):
                if inside_gc_barrier(self):
                    return 0
                op = e.op
                if op in (ida_hexrays.cot_memref, ida_hexrays.cot_memptr):
                    if not is_consumed_by_outer(self, e):
                        res = resolve_lvalue_chain(e)
                        if res is not None:
                            base, owner, off, is_raw = res
                            is_a0, a0_delta = check_is_arg0(base)
                            if is_a0:
                                off += a0_delta
                                if not owner or not is_object_like_type(owner):
                                    owner = arg0_type
                            is_static = owner.endswith("_StaticFields")
                            if is_a0 or is_object_like_type(owner):
                                kind, is_zero = classify_access(self, e)
                                field_accesses.append({
                                    "ownerType": owner, "isArg0": is_a0, "isStatic": is_static,
                                    "offset": off, "size": type_size(e.type), "kind": kind,
                                    "raw": is_raw, "tainted": is_base_tainted(base),
                                    "isZeroWrite": is_zero,
                                })
                elif op == ida_hexrays.cot_ptr:
                    res = resolve_addr(e.x)
                    if res is not None:
                        base, owner, off, is_raw = res
                        is_a0, a0_delta = check_is_arg0(base)
                        if is_a0:
                            off += a0_delta
                            if not owner or not is_object_like_type(owner):
                                owner = arg0_type
                        is_static = owner.endswith("_StaticFields")
                        if is_a0 or is_object_like_type(owner):
                            sz = int(e.ptrsize) if e.ptrsize and e.ptrsize > 0 else type_size(e.type)
                            kind, is_zero = classify_access(self, e)
                            field_accesses.append({
                                "ownerType": owner, "isArg0": is_a0, "isStatic": is_static,
                                "offset": off, "size": sz, "kind": kind,
                                "raw": is_raw, "tainted": is_base_tainted(base),
                                "isZeroWrite": is_zero,
                            })
                elif op == ida_hexrays.cot_fnum:
                    try:
                        val = float(e.fpc.fnum.float)
                        nb = int(e.fpc.nbytes)
                        p = self.parent_expr()
                        if p is not None and p.op == ida_hexrays.cot_fneg:
                            val = -val
                        if math.isfinite(val):
                            if nb == 4:
                                bits = struct.unpack("<I", struct.pack("<f", val))[0]
                                val_r = struct.unpack("<f", struct.pack("<I", bits))[0]
                            else:
                                nb = 8
                                bits = struct.unpack("<Q", struct.pack("<d", val))[0]
                                val_r = val
                            float_constants.append({"value": val_r, "bits": hex(bits), "nbytes": nb, "source": "fnum"})
                    except Exception:
                        pass
                elif op == ida_hexrays.cot_obj:
                    oea = int(e.obj_ea)
                    if IMAGE_BASE <= oea < IMAGE_END:
                        seg = ida_segment.getseg(oea)
                        if seg and ida_segment.get_segm_name(seg) == ".rdata":
                            oname = idc.get_name(oea) or ""
                            if not oname or oname.startswith(("dword_", "qword_", "xmmword_", "flt_", "dbl_")):
                                ts = str(e.type)
                                sz = type_size(e.type)
                                if ts == "float" or (sz == 4 and oname.startswith("flt_")):
                                    raw_b = ida_bytes.get_bytes(oea, 4)
                                    if raw_b and len(raw_b) == 4:
                                        bits = struct.unpack("<I", raw_b)[0]
                                        if bits not in SIMD_MASKS_32:
                                            val = struct.unpack("<f", raw_b)[0]
                                            if math.isfinite(val):
                                                float_constants.append({"value": val, "bits": hex(bits), "nbytes": 4, "source": "rdata_f32"})
                                elif ts == "double" or (sz == 8 and oname.startswith("dbl_")):
                                    raw_b = ida_bytes.get_bytes(oea, 8)
                                    if raw_b and len(raw_b) == 8:
                                        bits = struct.unpack("<Q", raw_b)[0]
                                        if bits not in SIMD_MASKS_64:
                                            val = struct.unpack("<d", raw_b)[0]
                                            if math.isfinite(val):
                                                float_constants.append({"value": val, "bits": hex(bits), "nbytes": 8, "source": "rdata_f64"})
                                elif sz == 16 and ("__m128" in ts or oname.startswith("xmmword_")):
                                    raw_b = ida_bytes.get_bytes(oea, 16)
                                    if raw_b and len(raw_b) == 16:
                                        u32s = struct.unpack("<4I", raw_b)
                                        u64s = struct.unpack("<2Q", raw_b)
                                        if not all(x in SIMD_MASKS_32 for x in u32s) and not all(x in SIMD_MASKS_64 for x in u64s):
                                            for lb in set(u32s):
                                                if lb in SIMD_MASKS_32:
                                                    continue
                                                exp = (lb >> 23) & 0xFF
                                                if 100 <= exp <= 155:
                                                    val = struct.unpack("<f", struct.pack("<I", lb))[0]
                                                    if math.isfinite(val):
                                                        float_constants.append({"value": val, "bits": hex(lb), "nbytes": 4, "source": "rdata_xmm"})
                return 0

        V().apply_to(cfunc.body, None)

        fa_seen = set()
        fa_dedup = []
        for fa in field_accesses:
            key = (fa["ownerType"], fa["isArg0"], fa["isStatic"], fa["offset"], fa["size"], fa["kind"], fa["raw"], fa["tainted"], fa["isZeroWrite"])
            if key not in fa_seen:
                fa_seen.add(key)
                fa_dedup.append(fa)

        fc_seen = set()
        fc_dedup = []
        for fc in float_constants:
            key = (fc["bits"], fc["nbytes"], fc["source"])
            if key not in fc_seen:
                fc_seen.add(key)
                fc_dedup.append(fc)

        catch_count = 0
        try:
            import ida_lines
            plines = [ida_lines.tag_remove(sl.line) for sl in cfunc.get_pseudocode()]
            for pi, pl in enumerate(plines):
                if "catch ( Il2CppExceptionWrapper" in pl:
                    if any("il2cpp_class_is_assignable_from" in s for s in plines[pi:pi + 15]):
                        catch_count += 1
        except Exception:
            pass

        return arg0_type, fa_dedup, fc_dedup, catch_count

    methods = []
    for ea in ${JSON.stringify(addresses)}:
        func = db.functions.get_at(ea)
        if not func and ida_funcs.add_func(ea):
            func = db.functions.get_at(ea)
        if not func:
            methods.append({"address": ea, "name": name_at(ea) or hex(ea),
                            "size": 0, "callees": [], "stringIds": [],
                            "arg0Type": "", "fieldAccesses": [], "floatConstants": [], "catchCount": 0, "missing": True})
            continue
        callees = set()
        string_ids = set()
        for insn in db.functions.get_instructions(func):
            targets = list(db.xrefs.calls_from_ea(insn.ea))
            targets += [j for j in db.xrefs.jumps_from_ea(insn.ea) if not func.start_ea <= j < func.end_ea]
            for target in targets:
                name = name_at(target)
                if name:
                    callees.add(name)
            for target in db.xrefs.data_refs_from_ea(insn.ea):
                name = name_at(target)
                if name and name.startswith("StringLiteral_"):
                    suffix = name.removeprefix("StringLiteral_")
                    if suffix.isdecimal():
                        string_ids.add(int(suffix))
        arg0_type, field_accesses, float_constants, catch_count = extract_ctree(ea)
        methods.append({"address": ea, "name": db.functions.get_name(func) or hex(ea),
                        "size": int(func.end_ea - func.start_ea),
                        "callees": sorted(callees), "stringIds": sorted(string_ids),
                        "arg0Type": arg0_type, "fieldAccesses": field_accesses,
                        "floatConstants": float_constants, "catchCount": catch_count})
    return methods
`,
      z.array(nativeMethod).length(addresses.length),
      180,
    );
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
