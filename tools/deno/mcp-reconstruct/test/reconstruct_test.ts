import { assert, assertEquals, assertFalse, assertMatch, assertRejects, assertStringIncludes } from "@std/assert";
import { join } from "@std/path";
import { DatabaseSync } from "node:sqlite";
import { readBatchConfig } from "../config.ts";
import { createCSharpReference } from "../csharp.ts";
import { describeTypedValue, isAddress } from "../game_image.ts";
import { cleanHexRays, emptyHexRaysHelpers, resolveHexRaysHelpers } from "../hexrays.ts";
import type { CheckReport } from "../checker.ts";
import { createStallTracker } from "../mcp_tools.ts";
import { createMonoIndex } from "../mono_index.ts";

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
