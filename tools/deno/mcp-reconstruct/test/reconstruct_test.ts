import { assert, assertEquals, assertFalse, assertMatch, assertRejects, assertStringIncludes } from "@std/assert";
import { join } from "@std/path";
import { DatabaseSync } from "node:sqlite";
import { readBatchConfig } from "../config.ts";
import { createCSharpReference } from "../csharp.ts";
import { describeTypedValue, isAddress, readGameImage } from "../game_image.ts";
import { cleanHexRays, emptyHexRaysHelpers, resolveHexRaysHelpers } from "../hexrays.ts";
import type { CheckReport } from "../checker.ts";
import { createStallTracker } from "../mcp_tools.ts";
import { createMonoIndex } from "../mono_index.ts";
import { loadRecoveryReport } from "../recovery_report.ts";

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

Deno.test("cleanHexRays preserves commented assignments, decodes hex _mm_shuffle_ps, and strips inline write barriers", () => {
  const raw = [
    "void __fastcall Foo(void *a1)",
    "{",
    "  float v1; // xmm0_4",
    "  void (__fastcall *v2)(void *); // rax",
    "",
    "  v1 = flt_180001000; // initial value",
    "  do {",
    "    _m_prefetchw(a1);",
    "    _InterlockedCompareExchange64(a1, 1, 0);",
    "  } while ( v1 != 0 );",
    "  v3 = _mm_shuffle_ps(a, b, 0xE4);",
    "}",
  ].join("\n");

  const cleaned = cleanHexRays(
    raw,
    () => undefined,
    (address, kind) => (address === 0x180001000 && kind === "flt" ? "float(1.5f)" : null),
  );

  assertFalse(cleaned.includes("float v1; // xmm0_4"));
  assertFalse(cleaned.includes("void (__fastcall *v2)"));
  assertStringIncludes(cleaned, "v1 = flt_180001000 /* float(1.5f) */; // initial value");
  assertFalse(cleaned.includes("do {"));
  assertFalse(cleaned.includes("_m_prefetchw"));
  assertStringIncludes(cleaned, "/* sse.lanes imm=228: (a.x, a.y, b.z, b.w) */");
});

Deno.test("cleanHexRays applies configurable helpers and degrades cleanly when helpers are empty", () => {
  const raw = [
    "void __fastcall Foo(void *a1)",
    "{",
    "  if ( byte_182000001 == 0 )",
    "  {",
    "    sub_180001110(&TypeInfo);",
    "    byte_182000001 = 1;",
    "  }",
    "  if ( dword_182000010 != 0 )",
    "  {",
    "    _m_prefetchw(a1);",
    "    _InterlockedCompareExchange64(a1, 1, 0);",
    "  }",
    "  sub_180002220(a1);",
    "  sub_180002230(a1);",
    "}",
  ].join("\n");

  const withHelpers = cleanHexRays(raw, () => undefined, () => null, {
    metadataInit: "sub_180001110",
    nullReference: "sub_180002220",
    indexOutOfRange: "sub_180002230",
    gcWriteBarrierGlobals: [0x182000010],
  });
  assertFalse(withHelpers.includes("sub_180001110"));
  assertFalse(withHelpers.includes("dword_182000010"));
  assertStringIncludes(withHelpers, "/* throw NullRef */;");
  assertStringIncludes(withHelpers, "/* throw IndexOutOfRange */;");

  const withoutHelpers = cleanHexRays(raw, () => undefined, () => null);
  assertStringIncludes(withoutHelpers, "sub_180001110");
  assertStringIncludes(withoutHelpers, "sub_180002220");
  assertStringIncludes(withoutHelpers, "sub_180002230");
});

Deno.test("cleanHexRays preserves real if (vN != 0) logic containing write barriers while stripping pure hoisted barriers", () => {
  const raw = [
    "void __fastcall AssignTarget(void *a1, void *v5, int v12)",
    "{",
    "  if ( v5 != 0 )",
    "  {",
    "    *(_QWORD *)(v5 + 24) = a1;",
    "    do {",
    "      _m_prefetchw(v5);",
    "      _InterlockedCompareExchange64(v5, 1, 0);",
    "    } while ( v1 != 0 );",
    "  }",
    "  if ( v12 != 0 )",
    "  {",
    "    v13 = qword_182000020;",
    "    _m_prefetchw(v13);",
    "    do {",
    "      v14 = *v13;",
    "    } while ( v14 != _InterlockedCompareExchange64(v13, v14 | 1, v14) );",
    "  }",
    "}",
  ].join("\n");

  const cleaned = cleanHexRays(raw, () => undefined, () => null);
  assertStringIncludes(cleaned, "if ( v5 != 0 )");
  assertStringIncludes(cleaned, "*(_QWORD *)(v5 + 24) = a1;");
  assertFalse(cleaned.includes("if ( v12 != 0 )"));
  assertFalse(cleaned.includes("_m_prefetchw"));
  assertFalse(cleaned.includes("_InterlockedCompareExchange64"));
});

Deno.test("cleanHexRays collapses multiline IL2CPP vtable calls while preserving casts, unknown slot indices, and non-standard calls", () => {
  const raw = [
    "void __fastcall Refresh(void *this, void *v9, void *v11, void *other)",
    "{",
    "  ((void (__fastcall *)(TMPro_TextMeshProUGUI_o *, System_String_o *, const MethodInfo *))rewardRp->klass->vtable._66_set_text.methodPtr)(",
    "    a1: rewardRp,",
    "    a2: StringLiteral_42,",
    "    a3: rewardRp->klass->vtable._66_set_text.method);",
    "  ((void (__fastcall *)(DroneMissionBase_o *, const MethodInfo *))activeMission->klass->vtable._13_Reset.methodPtr)(",
    "    a1: activeMission,",
    "    a2: activeMission->klass->vtable._13_Reset.method);",
    "  if ( ((unsigned int (__fastcall *)(MemberInfo_o *, const MethodInfo *))v11->klass->vtable._6_unknown.methodPtr)(",
    "         a1: v11,",
    "         a2: v11->klass->vtable._6_unknown.method) != 32",
    "    && ((unsigned int (__fastcall *)(MemberInfo_o *, const MethodInfo *))v11->klass->vtable._8_unknown.methodPtr)(",
    "         v11,",
    "         v11->klass->vtable._8_unknown.method) != 128 )",
    "  {",
    "    v14 = (System_String_o *)((__int64 (__fastcall *)(TMPro_TextMeshProUGUI_o *, const MethodInfo *))v9->klass->vtable._65_get_text.methodPtr)(",
    "                               a1: v9,",
    "                               a2: v9->klass->vtable._65_get_text.method);",
    "  }",
    "  if ( (((void (__fastcall *)(TMPro_TextMeshProUGUI_o *, System_String_o *, const MethodInfo *))description->klass->vtable._66_set_text.methodPtr)(",
    "          a1: description,",
    "          a2: ((System_String_o *(__fastcall *)(TMPro_TextMeshProUGUI_o *, const MethodInfo *))v9->klass->vtable._65_get_text.methodPtr)(",
    "                a1: v9,",
    "                a2: v9->klass->vtable._65_get_text.method),",
    "          a3: description->klass->vtable._66_set_text.method),",
    "        v9 == nullptr) )",
    "    return;",
    "  methodPtr = memberInfo->klass->vtable._7_unknown.methodPtr;",
    "  ((void (__fastcall *)(void *, const MethodInfo *))v9->klass->vtable._5_Ping.methodPtr)(",
    "    a1: other,",
    "    a2: v9->klass->vtable._5_Ping.method);",
    "}",
  ].join("\n");

  const cleaned = cleanHexRays(
    raw,
    (id) => (id === 42 ? "Hello, world" : undefined),
    () => null,
  );

  assertStringIncludes(cleaned, '  rewardRp->set_text(StringLiteral_42 /* "Hello, world" */);');
  assertStringIncludes(cleaned, "  activeMission->Reset();");
  assertStringIncludes(cleaned, "  if ( v11->vtable_6_unknown() != 32\n    && v11->vtable_8_unknown() != 128 )");
  assertStringIncludes(cleaned, "    v14 = (System_String_o *)v9->get_text();");
  assertStringIncludes(cleaned, "  if ( (description->set_text(v9->get_text()),\n        v9 == nullptr) )");
  assertStringIncludes(cleaned, "  methodPtr = memberInfo->klass->vtable._7_unknown.methodPtr;");
  // Mismatched receiver argument (`other` vs `v9`) must stay uncollapsed.
  assertStringIncludes(cleaned, "v9->klass->vtable._5_Ping.methodPtr");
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

Deno.test("describeTypedValue respects explicit symbol widths and short section tails", () => {
  const buf = new ArrayBuffer(16);
  const view = new DataView(buf);
  view.setFloat32(0, 1.5, true);
  view.setUint32(4, 0x7fc00000, true); // NaN in trailing bytes
  assertEquals(describeTypedValue(new DataView(buf, 0, 4), "flt"), "float(1.5f)");

  const shortBuf = new ArrayBuffer(8);
  new DataView(shortBuf).setFloat64(0, 3.25, true);
  assertEquals(describeTypedValue(new DataView(shortBuf), "dbl"), "double(3.25)");
  assertEquals(describeTypedValue(new DataView(shortBuf), "xmmword"), "double(3.25)");
});

Deno.test("readBatchConfig rejects escaping candidate directories and accepts inline config with overrides", async () => {
  const root = await Deno.realPath(await Deno.makeTempDir({ prefix: "mcp-reconstruct-config-" }));
  try {
    const workspace = join(root, "workspace");
    const taskDir = join(workspace, "task");
    const outsideDir = join(root, "outside");
    await Deno.mkdir(taskDir, { recursive: true });
    await Deno.mkdir(outsideDir, { recursive: true });
    await Deno.writeTextFile(join(taskDir, "Candidate.cs"), "class Candidate {}\n");
    await Deno.writeTextFile(join(outsideDir, "Candidate.cs"), "class Secret {}\n");
    await Deno.symlink(outsideDir, join(workspace, "linked"));
    const checkerDll = join(root, "checker.dll");
    await Deno.writeTextFile(checkerDll, "");

    const config = await readBatchConfig({
      inline: {
        checkerDll,
        workspaceRoot: workspace,
        workRoot: join(root, "work"),
        tasks: [{ fullType: "Example.Candidate", directory: "task" }],
      },
      overrides: [
        ["game.scriptingBackend", "il2cpp"],
        ["datasets.gameAssembly", "original/files/GameAssembly.dll"],
        ["datasets.idaDatabase", "extracted/ida-db/output/GameAssembly.dll.i64"],
        ["datasets.decompiledRoot", "extracted/decompiled-cs/output/cpp2il"],
        ["datasets.il2cppDatabase", "extracted/il2cpp-metadata/output/il2cpp.sqlite"],
        ["mcpReconstruct.tasks[0].fullType", "Example.Other"],
      ],
    });
    assertEquals(config.scriptingBackend, "il2cpp");
    assertEquals(config.idaUrl?.href, "http://127.0.0.1:8737/mcp");
    assertEquals(config.workspaceRoot, workspace);
    assertEquals(config.workRoot, join(root, "work"));
    assertEquals(config.tasks[0].fullType, "Example.Other");
    assertEquals(config.tasks[0].sourcePath, join(taskDir, "Candidate.cs"));
    assert(config.layout.sourceRoot.endsWith("/extracted/decompiled-cs/output/cpp2il/Assembly-CSharp"));

    // Mono backend does not require IDA or IL2CPP datasets and derives managedDir + sourceRoot cleanly.
    const monoConfig = await readBatchConfig({
      inline: {
        checkerDll,
        assembly: "Example.Plugin",
        workspaceRoot: workspace,
        tasks: [{ fullType: "Example.Candidate", directory: "task" }],
      },
      overrides: [
        ["game.scriptingBackend", "mono"],
        ["mcp.idaPro.url", null],
        ["datasets.il2cppDatabase", null],
        ["datasets.decompiledRoot", "extracted/decompiled-cs/output/managed"],
        ["datasets.managedDir", "original/files/Demo_Data/Managed"],
      ],
    });
    assertEquals(monoConfig.scriptingBackend, "mono");
    assertEquals(monoConfig.idaUrl, null);
    assert(monoConfig.layout.sourceRoot.endsWith("/extracted/decompiled-cs/output/managed/Example.Plugin"));
    assert(monoConfig.layout.managedDir?.endsWith("/original/files/Demo_Data/Managed"));

    // Defaults checkerDll to Sfm.Tools.dll and derives sourceRoot from datasets.decompiledRoot + assembly.
    const defaultDerived = await readBatchConfig({
      inline: {
        assembly: "Example.Plugin",
        workspaceRoot: workspace,
        tasks: [{ fullType: "Example.Candidate", directory: "task" }],
      },
      overrides: [
        ["game.scriptingBackend", "il2cpp"],
        ["datasets.gameAssembly", "original/files/GameAssembly.dll"],
        ["datasets.idaDatabase", "extracted/ida-db/output/GameAssembly.dll.i64"],
        ["datasets.decompiledRoot", "extracted/decompiled-cs/output/cpp2il"],
        ["datasets.il2cppDatabase", "extracted/il2cpp-metadata/output/il2cpp.sqlite"],
        ["mcpReconstruct.hexraysHelpers.metadataInit", "sub_180001110"],
        ["mcpReconstruct.hexraysHelpers.gcWriteBarrierGlobals", ["0x182000010"]],
      ],
    });
    assert(defaultDerived.checkerDll.endsWith("/Sfm.Tools.dll"));
    assert(defaultDerived.layout.sourceRoot.endsWith("/extracted/decompiled-cs/output/cpp2il/Example.Plugin"));
    assertEquals(defaultDerived.hexraysHelpers.metadataInit, "sub_180001110");
    assertEquals(defaultDerived.hexraysHelpers.gcWriteBarrierGlobals, [0x182000010]);

    await assertRejects(
      () =>
        readBatchConfig({
          inline: {
            checkerDll,
            workspaceRoot: workspace,
            tasks: [{ fullType: "Example.Candidate", directory: "../outside" }],
          },
        }),
      Error,
      "real subdirectory",
    );

    await assertRejects(
      () =>
        readBatchConfig({
          inline: {
            checkerDll,
            workspaceRoot: workspace,
            tasks: [{ fullType: "Example.Candidate", directory: "linked" }],
          },
        }),
      Error,
      "real subdirectory",
    );

    await Deno.symlink(join(outsideDir, "Candidate.cs"), join(workspace, "symlink-file-dir-target.cs"));
    const symlinkFileTask = join(workspace, "symlink-file-task");
    await Deno.mkdir(symlinkFileTask);
    await Deno.symlink(join(outsideDir, "Candidate.cs"), join(symlinkFileTask, "Candidate.cs"));
    await assertRejects(
      () =>
        readBatchConfig({
          inline: {
            checkerDll,
            workspaceRoot: workspace,
            tasks: [{ fullType: "Example.Candidate", directory: "symlink-file-task" }],
          },
        }),
      Error,
    );

    // Ensure non-empty error messages on missing required fields
    await assertRejects(
      () => readBatchConfig(),
      Error,
      "workspaceRoot and tasks",
    );
    assertMatch(config.tasks[0].sourcePath, /Candidate\.cs$/);
  } finally {
    await Deno.remove(root, { recursive: true });
  }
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
      CREATE TABLE types (id INTEGER PRIMARY KEY, image TEXT, namespace TEXT, name TEXT, kind TEXT, declaration TEXT);
      CREATE TABLE fields (type_id INTEGER, name TEXT, is_static INTEGER, is_const INTEGER, declaration TEXT);
      CREATE TABLE methods (type_id INTEGER, token_hex TEXT, name TEXT, declaration TEXT);
      CREATE TABLE strings (id INTEGER PRIMARY KEY, method_label TEXT, value TEXT);
      CREATE VIRTUAL TABLE fts_strings USING fts5(value, content='strings', content_rowid='id');
      INSERT INTO types VALUES (1, 'Assembly-CSharp.dll', 'Demo', 'Worker', 'class', 'public class Worker');
      INSERT INTO types VALUES (2, 'Assembly-CSharp.dll', 'Demo', 'Mode', 'enum', 'public enum Mode');
      INSERT INTO fields VALUES (1, 'speed', 0, 0, 'public float speed;');
      INSERT INTO fields VALUES (2, 'Fast', 1, 1, 'Fast = 1');
      INSERT INTO methods VALUES (1, '0x06000001', 'Run', 'public void Run()');
      INSERT INTO strings VALUES (1, 'Demo.Worker.Run', 'hello-mono');
      INSERT INTO fts_strings(fts_strings) VALUES('rebuild');
    `);
    const index = createMonoIndex(db, createCSharpReference("/tmp"), "Assembly-CSharp.dll");
    assert(index.hasType("Demo.Worker"));
    assertFalse(index.hasType("Demo.Missing"));
    assertStringIncludes(index.summarizeType("Demo.Worker").join("\n"), "[0x06000001] public void Run()");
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
  const scriptPath = join(import.meta.dirname!, "..", "scripts", "collect_facts.py");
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
  const scriptPath = join(import.meta.dirname!, "..", "scripts", "detect_helpers.py");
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

function buildSyntheticEhPe(): Uint8Array {
  const buf = new ArrayBuffer(0x600);
  const bytes = new Uint8Array(buf);
  const view = new DataView(buf);
  const writeAscii = (offset: number, text: string) => {
    for (let i = 0; i < text.length; i++) bytes[offset + i] = text.charCodeAt(i);
  };

  // DOS header -> PE header at 0x80
  writeAscii(0, "MZ");
  view.setUint32(0x3C, 0x80, true);

  // PE signature + COFF header (2 sections, PE32+ optional header size 0xF0)
  writeAscii(0x80, "PE\0\0");
  view.setUint16(0x84, 0x8664, true); // AMD64
  view.setUint16(0x86, 2, true); // NumberOfSections
  view.setUint16(0x94, 0xF0, true); // SizeOfOptionalHeader
  view.setUint16(0x96, 0x2022, true); // EXECUTABLE_IMAGE | LARGE_ADDRESS_AWARE | DLL

  // PE32+ Optional Header at 0x98
  const opt = 0x98;
  view.setUint16(opt, 0x020B, true); // PE32+
  view.setBigUint64(opt + 24, 0x180000000n, true); // ImageBase
  view.setUint32(opt + 32, 0x1000, true); // SectionAlignment
  view.setUint32(opt + 36, 0x200, true); // FileAlignment
  view.setUint32(opt + 56, 0x4000, true); // SizeOfImage
  view.setUint32(opt + 60, 0x200, true); // SizeOfHeaders
  view.setUint32(opt + 108, 16, true); // NumberOfRvaAndSizes
  // DataDirectory[3] = EXCEPTION (.pdata at RVA 0x2000, 6 entries * 12 bytes = 72)
  view.setUint32(opt + 112 + 3 * 8, 0x2000, true);
  view.setUint32(opt + 112 + 3 * 8 + 4, 6 * 12, true);

  // Section headers at 0x188
  const writeSection = (idx: number, name: string, rva: number, rawPtr: number) => {
    const s = 0x188 + idx * 40;
    writeAscii(s, name);
    view.setUint32(s + 8, 0x200, true); // VirtualSize
    view.setUint32(s + 12, rva, true); // VirtualAddress
    view.setUint32(s + 16, 0x200, true); // SizeOfRawData
    view.setUint32(s + 20, rawPtr, true); // PointerToRawData
    view.setUint32(s + 36, 0x40000040, true); // IMAGE_SCN_CNT_INITIALIZED_DATA | IMAGE_SCN_MEM_READ
  };
  writeSection(0, ".pdata", 0x2000, 0x200);
  writeSection(1, ".xdata", 0x3000, 0x400);

  // .pdata (file offset 0x200, RVA 0x2000): sorted RUNTIME_FUNCTION entries
  const entries: [number, number, number][] = [
    [0x1000, 0x1100, 0x3000], // FH4 function
    [0x1100, 0x1180, 0x3010], // Chained UNWIND_INFO -> FH4 parent
    [0x1200, 0x1300, 0x3100], // FH3 function
    [0x1300, 0x1380, 0x3180], // Non-EH function
    [0x1400, 0x1440, 0x3180], // FH4 catch funclet
    [0x1500, 0x1540, 0x3180], // FH3 catch funclet
  ];
  entries.forEach(([begin, end, unwind], i) => {
    const off = 0x200 + i * 12;
    view.setUint32(off, begin, true);
    view.setUint32(off + 4, end, true);
    view.setUint32(off + 8, unwind, true);
  });

  // .xdata (file offset 0x400, RVA 0x3000)
  const x = 0x400;
  // 0x3000: UNWIND_INFO (version=1, flags=UNW_FLAG_EHANDLER=1 -> 0x09), 0 codes, handler=0x1000, FuncInfo4=0x3020
  bytes[x + 0x00] = (1 << 3) | 1;
  view.setUint32(x + 0x04, 0x1000, true);
  view.setUint32(x + 0x08, 0x3020, true);

  // 0x3010: UNWIND_INFO (version=1, flags=UNW_FLAG_CHAININFO=4 -> 0x21), 0 codes, parent RUNTIME_FUNCTION (unwind=0x3000)
  bytes[x + 0x10] = (4 << 3) | 1;
  view.setUint32(x + 0x14, 0x1000, true);
  view.setUint32(x + 0x18, 0x1100, true);
  view.setUint32(x + 0x1C, 0x3000, true);

  // 0x3020: FH4 FuncInfo4 (header=0x10 TryBlockMap only, dispTryBlockMap=0x3040)
  bytes[x + 0x20] = 0x10;
  view.setUint32(x + 0x21, 0x3040, true);

  // 0x3040: FH4 TryBlockMap (1 try block: tryLow=0, tryHigh=0, catchHigh=1, handlerMapRva=0x3060)
  const fh4Small = (n: number) => (n << 1) & 0xFF;
  bytes[x + 0x40] = fh4Small(1);
  bytes[x + 0x41] = fh4Small(0);
  bytes[x + 0x42] = fh4Small(0);
  bytes[x + 0x43] = fh4Small(1);
  view.setUint32(x + 0x44, 0x3060, true);

  // 0x3060: FH4 HandlerMap (1 handler: flags=0x10 [contCount=1, relative], funcletRva=0x1400, contOff=0x40)
  bytes[x + 0x60] = fh4Small(1);
  bytes[x + 0x61] = 0x10;
  view.setUint32(x + 0x62, 0x1400, true);
  bytes[x + 0x66] = fh4Small(0x40);

  // 0x3100: UNWIND_INFO for FH3 function (UNW_FLAG_EHANDLER, FuncInfo3=0x3120)
  bytes[x + 0x100] = (1 << 3) | 1;
  view.setUint32(x + 0x104, 0x1000, true);
  view.setUint32(x + 0x108, 0x3120, true);

  // 0x3120: FH3 FuncInfo (magic=0x19930522, nTryBlocks=1 at +12, dispTryBlockMap=0x3140 at +16)
  view.setUint32(x + 0x120, 0x19930522, true);
  view.setUint32(x + 0x120 + 12, 1, true);
  view.setUint32(x + 0x120 + 16, 0x3140, true);

  // 0x3140: FH3 TryBlockMapEntry (nCatches=1 at +12, dispHandlers=0x3160 at +16)
  view.setInt32(x + 0x140 + 12, 1, true);
  view.setUint32(x + 0x140 + 16, 0x3160, true);

  // 0x3160: FH3 HandlerType (dispOfHandler=0x1500 at +12)
  view.setUint32(x + 0x160 + 12, 0x1500, true);

  // 0x3180: plain UNWIND_INFO (no EH flags)
  bytes[x + 0x180] = 1;

  return bytes;
}

Deno.test("readGameImage.findCatchFunclets parses MSVC FH4, chained UNWIND_INFO, and FH3 catch funclets", async () => {
  const dir = await Deno.makeTempDir({ prefix: "mcp-reconstruct-pe-" });
  try {
    const pePath = join(dir, "GameAssembly.dll");
    await Deno.writeFile(pePath, buildSyntheticEhPe());
    const image = await readGameImage(pePath);

    assertEquals(image.findCatchFunclets(0x180001000), [
      { address: 0x180001400, continuations: [0x180001040] },
    ]);
    assertEquals(image.findCatchFunclets(0x180001100), [
      { address: 0x180001400, continuations: [0x180001140] },
    ]);
    assertEquals(image.findCatchFunclets(0x180001200), [
      { address: 0x180001500, continuations: [] },
    ]);
    assertEquals(image.findCatchFunclets(0x180001300), []);
  } finally {
    await Deno.remove(dir, { recursive: true });
  }
});
