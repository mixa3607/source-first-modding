import { assert, assertEquals, assertFalse, assertStringIncludes } from "@std/assert";
import { join } from "@std/path";
import { DatabaseSync } from "node:sqlite";
import type { CheckReport } from "../reconstruct/checker.ts";
import { createCSharpReference } from "../reconstruct/csharp.ts";
import { isAddress } from "../reconstruct/game_image.ts";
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
