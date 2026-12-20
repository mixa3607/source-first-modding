import { assert, assertEquals, assertFalse, assertStringIncludes } from "@std/assert";
import { join } from "@std/path";
import { DatabaseSync } from "node:sqlite";
import type { CheckReport } from "../reconstruct/checker.ts";
import { createCSharpReference } from "../reconstruct/csharp.ts";
import { isAddress } from "../reconstruct/game_image.ts";
import { annotateStringLiterals, emptyHexRaysHelpers, resolveHexRaysHelpers } from "../reconstruct/hexrays.ts";
import { createStallTracker } from "../reconstruct/mcp_tools.ts";
import { createMonoIndex } from "../reconstruct/mono_index.ts";
import { loadRecoveryReport } from "../reconstruct/recovery_report.ts";

Deno.test("C# lookup searches code queries with leading dots or regex punctuation without crashing", async () => {
  const root = await Deno.realPath(await Deno.makeTempDir({ prefix: "mcp-reconstruct-cs-" }));
  try {
    await Deno.mkdir(join(root, "Game", "Player"), { recursive: true });
    await Deno.writeTextFile(
      join(root, "Game", "Player", "Closet.cs"),
      "namespace Game.Player;\nclass Closet {\n  void Run() { state.SetClosetMode(true); TransStage(1); }\n}\n",
    );

    const reference = createCSharpReference(root);
    const dotQuery = await reference.lookup(".SetClosetMode(");
    assertStringIncludes(dotQuery, "Closet.cs");
    assertStringIncludes(dotQuery, ".SetClosetMode(true)");

    const parenQuery = await reference.lookup("TransStage(");
    assertStringIncludes(parenQuery, "TransStage(1)");

    const fileQuery = await reference.lookup("Closet");
    assertStringIncludes(fileQuery, "class Closet");
  } finally {
    await Deno.remove(root, { recursive: true });
  }
});

Deno.test("hexrays Python Ctree package prunes boilerplate, decodes SSE/constants, matches vtables, and strips hdrlines", async () => {
  const scriptsDir = join(import.meta.dirname!, "..", "reconstruct", "scripts");
  const probe = `
import struct, sys, types
sys.path.insert(0, ${JSON.stringify(scriptsDir)})
from hexrays import ast_utils, cleaner, constants, ctree_passes

hr = types.SimpleNamespace(
    cot_cast=1, cot_lnot=2, cot_eq=3, cot_ne=4, cot_obj=5, cot_num=6,
    cot_call=7, cot_helper=8, cot_asg=9, cot_var=10, cot_memptr=11, cot_memref=12,
    cit_block=20, cit_if=21, cit_expr=22, cit_do=23, cit_empty=24, cit_try=25,
)
names = {
    0x180001110: "sub_180001110",
    0x180001200: "il2cpp_runtime_class_init",
    0x180001300: "il2cpp_class_is_assignable_from",
    0x180002000: "flt_180002000",
    0x180002010: "xmmword_180002010",
}
idc = types.SimpleNamespace(get_name=lambda ea: names.get(ea, ""))

num = lambda v: types.SimpleNamespace(op=hr.cot_num, n=types.SimpleNamespace(_value=v))
obj = lambda ea: types.SimpleNamespace(op=hr.cot_obj, obj_ea=ea)
var = lambda idx: types.SimpleNamespace(op=hr.cot_var, v=types.SimpleNamespace(idx=idx))
helper = lambda name: types.SimpleNamespace(op=hr.cot_helper, helper=name)
call = lambda callee, *args: types.SimpleNamespace(op=hr.cot_call, x=callee, a=list(args))
expr_stmt = lambda e: types.SimpleNamespace(op=hr.cit_expr, cexpr=e)
block = lambda *stmts: types.SimpleNamespace(op=hr.cit_block, cblock=list(stmts))
if_stmt = lambda cond, then_b, else_b=None: types.SimpleNamespace(
    op=hr.cit_if, cif=types.SimpleNamespace(expr=cond, ithen=then_b, ielse=else_b)
)

# 1. Metadata init guard, cctor check, and GC write barrier pruned; real if (v5 != 0) preserved
meta_if = if_stmt(
    types.SimpleNamespace(op=hr.cot_eq, x=obj(0x182000001), y=num(0)),
    block(
        expr_stmt(call(obj(0x180001110))),
        expr_stmt(types.SimpleNamespace(op=hr.cot_asg, x=obj(0x182000001), y=num(1))),
    ),
)
cctor_if = if_stmt(
    types.SimpleNamespace(op=hr.cot_eq, x=var(1), y=num(0)),
    block(expr_stmt(call(obj(0x180001200)))),
)
gc_if = if_stmt(
    types.SimpleNamespace(op=hr.cot_ne, x=obj(0x182000010), y=num(0)),
    block(
        expr_stmt(call(helper("_m_prefetchw"), var(0))),
        expr_stmt(call(helper("_InterlockedCompareExchange64"), var(0), num(1), num(0))),
    ),
)
real_if = if_stmt(
    types.SimpleNamespace(op=hr.cot_ne, x=var(5), y=num(0)),
    block(expr_stmt(types.SimpleNamespace(op=hr.cot_memptr, x=var(5), m=24))),
)
kept = ctree_passes.prune_block_statements(
    [meta_if, cctor_if, gc_if, real_if],
    {"metadataInit": "sub_180001110", "gcWriteBarrierGlobals": [0x182000010]},
    hr,
    idc,
)
assert kept == [real_if], f"Unexpected kept statements: {kept}"

# 2. SSE shuffle and unpacklo lane decoding directly from cot_num AST
shuf = call(helper("_mm_shuffle_ps"), var(1), var(2), num(0xE4))
assert ctree_passes.describe_sse_call(shuf, hr, idc) == "/* sse.lanes imm=228: (a.x, a.y, b.z, b.w) */"
unpack_zero = call(helper("_mm_unpacklo_ps"), var(1), num(0))
assert ctree_passes.describe_sse_call(unpack_zero, hr, idc) == "/* sse.lanes: (a.x, 0, a.y, 0) */"

# 3. Read-only .rdata constant decoding from cot_obj
mem = {
    0x180002000: struct.pack("<f", 1.5),
    0x180002010: struct.pack("<4f", 1.0, 0.0, 0.0, 0.0),
}
ida_bytes = types.SimpleNamespace(get_bytes=lambda ea, sz: mem.get(ea, b"")[:sz])
ida_seg = types.SimpleNamespace(SEGPERM_WRITE=2, getseg=lambda ea: types.SimpleNamespace(perm=4))
fake_cfunc = types.SimpleNamespace(body=block(expr_stmt(obj(0x180002000)), expr_stmt(obj(0x180002010))))
ro = constants.collect_ro_constants(fake_cfunc, 0x180000000, 0x181000000, hr, ida_bytes, ida_seg, idc)
assert "1.5f" in ro["flt_180002000"], ro
assert ro["xmmword_180002010"] == "xmm(1f, 0f, 0f, 0f)", ro

# 4. Vtable call AST matching (exact receiver match required)
def mk_vtable(recv_var, arg0_var, slot_field):
    klass = types.SimpleNamespace(op=hr.cot_memptr, x=recv_var, member_name="klass")
    vtable = types.SimpleNamespace(op=hr.cot_memptr, x=klass, member_name="vtable")
    slot = types.SimpleNamespace(op=hr.cot_memref, x=vtable, member_name=slot_field)
    mptr = types.SimpleNamespace(op=hr.cot_memref, x=slot, member_name="methodPtr")
    meth = types.SimpleNamespace(op=hr.cot_memref, x=slot, member_name="method")
    return call(types.SimpleNamespace(op=hr.cot_cast, x=mptr), arg0_var, var(9), meth)

assert ctree_passes.match_vtable_call(mk_vtable(var(1), var(1), "_66_set_text"), hr) == ("66", "set_text", 1)
assert ctree_passes.match_vtable_call(mk_vtable(var(1), var(2), "_5_Ping"), hr) is None

# 5. cit_try catch counting via AST
try_insn = types.SimpleNamespace(
    op=hr.cit_try,
    ctry=types.SimpleNamespace(
        body=block(),
        catch=[types.SimpleNamespace(body=block(expr_stmt(call(obj(0x180001300)))))],
    ),
)
assert ctree_passes.count_il2cpp_catches(types.SimpleNamespace(body=block(try_insn)), hr, idc) == 1

# 6. hdrlines preamble stripping
stripped = cleaner.strip_hdrlines(["void Foo()", "{", "  int v1; // eax", "", "  return;", "}"], 4)
assert stripped == ["void Foo()", "{", "", "  return;", "}"], stripped
`;

  const result = await new Deno.Command("python3", { args: ["-c", probe] }).output();
  const stderr = new TextDecoder().decode(result.stderr);
  assertEquals(result.code, 0, stderr);
});

Deno.test("annotateStringLiterals skips already-annotated literals and annotates unresolved ones", () => {
  const input = 'Foo(StringLiteral_1 /* "already" */, StringLiteral_2);';
  const out = annotateStringLiterals(input, (id) => (id === 2 ? "hello" : "other"));
  assertEquals(out, 'Foo(StringLiteral_1 /* "already" */, StringLiteral_2 /* "hello" */);');
});

Deno.test("loadRecoveryReport rolls nested state machines and generics into top-level summaries and degrades cleanly when missing", async () => {
  const dir = await Deno.makeTempDir({ prefix: "mcp-reconstruct-rr-" });
  try {
    assertEquals(loadRecoveryReport(join(dir, "missing.json"), "Assembly-CSharp"), null);

    const reportPath = join(dir, "recovery-report.json");
    await Deno.writeTextFile(
      reportPath,
      JSON.stringify({
        flaggedMethods: [
          {
            assembly: "Assembly-CSharp.dll",
            type: "Canary.Torture.ControlFlowAndAsyncTorture+<ComputeAsync>d__7",
            method: "MoveNext",
            rva: "0x1CECD0",
            status: "ok",
            hasNativeEhHandler: true,
            issues: [
              { code: "NativeExceptionHandler" },
              { code: "UninitializedLocalRead" },
              { code: "UninitializedLocalRead" },
              { code: "InvalidStoreType" },
            ],
          },
          {
            assembly: "Assembly-CSharp.dll",
            type: "Canary.Torture.TaggedPair`2",
            method: "GetHashCode",
            rva: "0x1D0000",
            status: "ok",
            issues: [{ code: "InvalidOperandType" }],
          },
          {
            assembly: "Other.dll",
            type: "Canary.Torture.ControlFlowAndAsyncTorture",
            method: "Ignored",
            rva: "0x1",
            issues: [{ code: "MethodNotFound" }],
          },
        ],
      }),
    );

    const index = loadRecoveryReport(reportPath, "Assembly-CSharp");
    assert(index !== null);
    const asyncLines = index.summarizeType("Canary.Torture.ControlFlowAndAsyncTorture").join("\n");
    assertStringIncludes(
      asyncLines,
      "- <ComputeAsync>d__7.MoveNext [0x1CECD0]: NativeExceptionHandler, InvalidStoreType, UninitializedLocalRead×2",
    );
    assertFalse(asyncLines.includes("Ignored"));

    const genericLines = index.summarizeType("Canary.Torture.TaggedPair<TKey, TValue>").join("\n");
    assertStringIncludes(genericLines, "- GetHashCode [0x1D0000]: InvalidOperandType");

    assertEquals(index.summarizeType("Canary.CleanType"), []);
  } finally {
    await Deno.remove(dir, { recursive: true });
  }
});

Deno.test("resolveHexRaysHelpers reports auto-detected, config-matched, missing, and mismatched helpers", () => {
  const detected = {
    metadataInit: "sub_180001110",
    nullReference: "sub_180002220",
    indexOutOfRange: null,
    gcWriteBarrierGlobals: [0x182000020, 0x182000010],
  };

  // 1. Empty config uses auto-detected values and warns when auto-detection finds nothing.
  const autoOnly = resolveHexRaysHelpers(emptyHexRaysHelpers, detected);
  assertEquals(autoOnly.helpers.metadataInit, "sub_180001110");
  assertEquals(autoOnly.helpers.nullReference, "sub_180002220");
  assertEquals(autoOnly.helpers.indexOutOfRange, null);
  assertEquals(autoOnly.helpers.gcWriteBarrierGlobals, [0x182000010, 0x182000020]);
  assert(autoOnly.logs.some((l) => l.level === "info" && l.message.includes("auto-detected sub_180001110")));
  assert(autoOnly.logs.some((l) => l.level === "warn" && l.message.includes("indexOutOfRange: not configured")));

  // 2. Config overrides auto-detection, logs matches at info, and warns on discrepancies.
  const mixed = resolveHexRaysHelpers(
    {
      metadataInit: "sub_180001110",
      nullReference: "sub_180009999",
      indexOutOfRange: "sub_180003330",
      gcWriteBarrierGlobals: [0x182000010, 0x182000030],
    },
    detected,
  );
  assertEquals(mixed.helpers.metadataInit, "sub_180001110");
  assertEquals(mixed.helpers.nullReference, "sub_180009999");
  assertEquals(mixed.helpers.indexOutOfRange, "sub_180003330");
  assertEquals(mixed.helpers.gcWriteBarrierGlobals, [0x182000010, 0x182000030]);
  assert(
    mixed.logs.some((l) =>
      l.level === "info" && l.message.includes("metadataInit: sub_180001110 (from config, matches")
    ),
  );
  assert(
    mixed.logs.some((l) =>
      l.level === "warn" &&
      l.message.includes("nullReference: config=sub_180009999 differs from auto-detected=sub_180002220")
    ),
  );
  assert(
    mixed.logs.some((l) =>
      l.level === "info" &&
      l.message.includes("indexOutOfRange: sub_180003330 (from config; auto-detection found no match)")
    ),
  );
  assert(
    mixed.logs.some((l) =>
      l.level === "warn" &&
      l.message.includes(
        "gcWriteBarrierGlobals: config=[0x182000010, 0x182000030] differs from auto-detected=[0x182000010, 0x182000020]",
      )
    ),
  );

  // 3. Non-incremental GC builds (no inline write barriers observed) log info rather than warn.
  const noGc = resolveHexRaysHelpers(
    emptyHexRaysHelpers,
    { ...detected, gcWriteBarrierGlobals: [] },
    { gcWriteBarriersPresent: false },
  );
  assertEquals(noGc.helpers.gcWriteBarrierGlobals, []);
  assert(
    noGc.logs.some((l) =>
      l.level === "info" && l.message.includes("gcWriteBarrierGlobals: none (no inline GC write barriers")
    ),
  );
  assertFalse(noGc.logs.some((l) => l.level === "warn" && l.message.includes("gcWriteBarrierGlobals")));
});

Deno.test("isAddress rejects alphabetic identifiers and accepts 64-bit hex addresses", () => {
  assertFalse(isAddress("FadeA"));
  assertFalse(isAddress("Fade1"));
  assertFalse(isAddress("Added"));
  assert(isAddress("0x00000001804b1680"));
  assert(isAddress("1804b1680"));
  assert(isAddress("0x10"));
});

function makeCheckReport(passed: boolean, compileCount: number, semanticCount = 0): CheckReport {
  return {
    passed,
    artifacts: [],
    compileErrors: Array.from({ length: compileCount }, (_, i) => `CS000${i}`),
    contractMismatches: [],
    semanticMismatches: Array.from({ length: semanticCount }, (_, i) => `Missing call ${i}`),
    semanticWarnings: [],
    nativeCoverage: { checkedMethods: 1, expectedMethods: 1 },
  };
}

Deno.test("createMonoIndex summarizes types and resolves enum, type, field, and string lookups", async () => {
  const db = new DatabaseSync(":memory:");
  try {
    db.exec(`
      CREATE TABLE types (id INTEGER PRIMARY KEY, image TEXT, namespace TEXT, name TEXT, kind TEXT, enclosing_type_id INTEGER, declaration TEXT);
      CREATE TABLE fields (type_id INTEGER, name TEXT, is_static INTEGER, is_const INTEGER, declaration TEXT);
      CREATE TABLE methods (type_id INTEGER, token_hex TEXT, name TEXT, declaration TEXT);
      CREATE TABLE strings (id INTEGER PRIMARY KEY, method_label TEXT, value TEXT);
      CREATE VIRTUAL TABLE fts_strings USING fts5(value, content='strings', content_rowid='id');
      INSERT INTO types VALUES (1, 'Assembly-CSharp.dll', 'Demo', 'Worker', 'class', NULL, 'public class Worker');
      INSERT INTO types VALUES (2, 'Assembly-CSharp.dll', 'Demo', 'Mode', 'enum', NULL, 'public enum Mode');
      INSERT INTO types VALUES (3, 'Assembly-CSharp.dll', 'Demo', 'Worker.State', 'enum', 1, 'public enum Worker.State');
      INSERT INTO fields VALUES (1, 'speed', 0, 0, 'public float speed;');
      INSERT INTO fields VALUES (2, 'Fast', 1, 1, 'Fast = 1');
      INSERT INTO methods VALUES (1, '0x06000001', 'Run', 'public void Run()');
      INSERT INTO strings VALUES (1, 'Demo.Worker.Run', 'hello-mono');
      INSERT INTO fts_strings(fts_strings) VALUES('rebuild');
    `);
    const index = createMonoIndex(db, createCSharpReference("/tmp"), "Assembly-CSharp.dll");
    assert(index.hasType("Demo.Worker"));
    assertFalse(index.hasType("Demo.Missing"));
    const summary = index.summarizeType("Demo.Worker").join("\n");
    assertStringIncludes(summary, "[0x06000001] public void Run()");
    assertStringIncludes(summary, "Worker.State");
    assertStringIncludes(await index.lookupEnum("Mode"), "Fast = 1");
    assertStringIncludes(await index.lookupType("Worker"), "public float speed;");
    assertStringIncludes(index.lookupField("speed"), "Demo.Worker: public float speed;");
    assertStringIncludes(index.lookupString("hello-mono"), "[Demo.Worker.Run]");
  } finally {
    db.close();
  }
});

Deno.test("createStallTracker resets on progress, warns before threshold, and triggers stall at limit", () => {
  const tracker = createStallTracker(3);

  // Initial failure establishes best = 4 (progress)
  assertEquals(tracker.record(makeCheckReport(false, 4)), {
    stalled: false,
    warning: false,
    stalledCount: 0,
    bestIssueCount: 4,
    issueCount: 4,
  });

  // Strict improvement to 2 resets stalled count
  assertEquals(tracker.record(makeCheckReport(false, 1, 1)), {
    stalled: false,
    warning: false,
    stalledCount: 0,
    bestIssueCount: 2,
    issueCount: 2,
  });

  // Non-improving checks increment stalledCount: 1 -> 2 (warning) -> 3 (stalled)
  assertEquals(tracker.record(makeCheckReport(false, 2)), {
    stalled: false,
    warning: false,
    stalledCount: 1,
    bestIssueCount: 2,
    issueCount: 2,
  });
  assertEquals(tracker.record(makeCheckReport(false, 3)), {
    stalled: false,
    warning: true,
    stalledCount: 2,
    bestIssueCount: 2,
    issueCount: 3,
  });
  assertEquals(tracker.record(makeCheckReport(false, 0, 2)), {
    stalled: true,
    warning: false,
    stalledCount: 3,
    bestIssueCount: 2,
    issueCount: 2,
  });

  // Pass resets tracker
  assertEquals(tracker.record(makeCheckReport(true, 0)), {
    stalled: false,
    warning: false,
    stalledCount: 0,
    bestIssueCount: 0,
    issueCount: 0,
  });

  // Disabled tracker (0) never warns or stalls
  const disabled = createStallTracker(0);
  disabled.record(makeCheckReport(false, 2));
  assertEquals(disabled.record(makeCheckReport(false, 2)).stalled, false);
  assertEquals(disabled.record(makeCheckReport(false, 2)).warning, false);
});

Deno.test("findTypeSource strips generic type arguments for nested and top-level types", async () => {
  const root = await Deno.makeTempDir({ prefix: "mcp-reconstruct-generic-" });
  try {
    await Deno.mkdir(join(root, "Demo"));
    const targetFile = join(root, "Demo", "Pool.cs");
    await Deno.writeTextFile(targetFile, "namespace Demo { public class Pool<T> {} }\n");

    const reference = createCSharpReference(root);
    const resolved = await reference.findTypeSource("Demo", "Pool<T>.Entry");
    assertEquals(resolved, await Deno.realPath(targetFile));
  } finally {
    await Deno.remove(root, { recursive: true });
  }
});

Deno.test("collect_facts._unwrap_var_idx unwraps inline cot_asg and cot_cast around a tainted lvar", async () => {
  const scriptPath = join(import.meta.dirname!, "..", "reconstruct", "scripts", "collect_facts.py");
  const probe = [
    "import importlib.util, types",
    `spec = importlib.util.spec_from_file_location("collect_facts", ${JSON.stringify(scriptPath)})`,
    "mod = importlib.util.module_from_spec(spec)",
    "spec.loader.exec_module(mod)",
    "hr = types.SimpleNamespace(cot_cast=1, cot_asg=2, cot_var=3, cot_call=4)",
    "var0 = types.SimpleNamespace(op=hr.cot_var, v=types.SimpleNamespace(idx=0))",
    "asg = types.SimpleNamespace(op=hr.cot_asg, x=var0)",
    "casted_asg = types.SimpleNamespace(op=hr.cot_cast, x=asg)",
    "call_expr = types.SimpleNamespace(op=hr.cot_call)",
    "assert mod._unwrap_var_idx(asg, hr) == 0",
    "assert mod._unwrap_var_idx(casted_asg, hr) == 0",
    "assert mod._unwrap_var_idx(call_expr, hr) is None",
  ].join("\n");

  const result = await new Deno.Command("python3", { args: ["-c", probe] }).output();
  const stderr = new TextDecoder().decode(result.stderr);
  assertEquals(result.code, 0, stderr);
});

Deno.test("detect_helpers AST utilities resolve goto-chained calls, pointer null guards, and byte init guards", async () => {
  const scriptPath = join(import.meta.dirname!, "..", "reconstruct", "scripts", "detect_helpers.py");
  const probe = [
    "import importlib.util, types",
    `spec = importlib.util.spec_from_file_location("detect_helpers", ${JSON.stringify(scriptPath)})`,
    "mod = importlib.util.module_from_spec(spec)",
    "spec.loader.exec_module(mod)",
    "hr = types.SimpleNamespace(cot_cast=1, cot_lnot=2, cot_eq=3, cot_lor=4, cot_obj=5, cot_num=6, cot_call=7, cit_block=10, cit_goto=11, cit_expr=12)",
    "byte_t = types.SimpleNamespace(get_size=lambda: 1, is_ptr=lambda: False)",
    "ptr_t = types.SimpleNamespace(get_size=lambda: 8, is_ptr=lambda: True)",
    "zero = types.SimpleNamespace(op=hr.cot_num, n=types.SimpleNamespace(_value=0), type=byte_t)",
    "guard = types.SimpleNamespace(op=hr.cot_obj, obj_ea=0x182000001, type=byte_t)",
    "assert mod._is_byte_zero_guard(types.SimpleNamespace(op=hr.cot_eq, x=guard, y=zero), 0x180000000, 0x184000000, hr) == 0x182000001",
    "ptr_var = types.SimpleNamespace(op=99, type=ptr_t)",
    "assert mod._is_null_cond(types.SimpleNamespace(op=hr.cot_eq, x=ptr_var, y=zero), hr)",
    "assert mod._is_null_cond(types.SimpleNamespace(op=hr.cot_lnot, x=ptr_var), hr)",
    "call_insn = types.SimpleNamespace(op=hr.cit_expr, cexpr=types.SimpleNamespace(op=hr.cot_call, x=types.SimpleNamespace(op=hr.cot_obj, obj_ea=0x180257E10)))",
    "goto_insn = types.SimpleNamespace(op=hr.cit_goto, cgoto=types.SimpleNamespace(label_num=40))",
    "blk = types.SimpleNamespace(op=hr.cit_block, cblock=[goto_insn])",
    "assert mod._first_call_target(blk, {40: call_insn}, hr) == 0x180257E10",
  ].join("\n");

  const result = await new Deno.Command("python3", { args: ["-c", probe] }).output();
  const stderr = new TextDecoder().decode(result.stderr);
  assertEquals(result.code, 0, stderr);
});
