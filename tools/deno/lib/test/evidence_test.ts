import { DatabaseSync } from "node:sqlite";
import { assertEquals, assertExists, assertMatch } from "@std/assert";
import { join } from "@std/path";
import { openEvidence } from "../reconstruct/evidence.ts";
import { splitLookupQuery } from "../reconstruct/backend.ts";
import { createTypeRowsResolver } from "../reconstruct/metadata_index.ts";
import { parseFullType, stripGenericArguments } from "../reconstruct/types.ts";

async function createSyntheticEvidence() {
  const root = await Deno.realPath(await Deno.makeTempDir({ prefix: "mcp-reconstruct-evidence-" }));
  const il2cppDatabase = join(root, "il2cpp.sqlite");
  const unityDatabase = join(root, "unity-assets.sqlite");
  const sourceRoot = join(root, "src");
  await Deno.mkdir(sourceRoot, { recursive: true });

  {
    using db = new DatabaseSync(il2cppDatabase);
    db.exec(`
      CREATE TABLE types (
        id INTEGER PRIMARY KEY,
        image TEXT NOT NULL,
        namespace TEXT NOT NULL,
        name TEXT NOT NULL,
        kind TEXT NOT NULL,
        enclosing_type_id INTEGER,
        enum_underlying_nbytes INTEGER,
        declaration TEXT NOT NULL
      );
      CREATE TABLE fields (
        id INTEGER PRIMARY KEY AUTOINCREMENT,
        type_id INTEGER NOT NULL,
        name TEXT NOT NULL,
        type_name TEXT NOT NULL,
        offset INTEGER,
        offset_hex TEXT,
        is_static INTEGER NOT NULL,
        is_const INTEGER NOT NULL,
        is_private INTEGER NOT NULL,
        is_internal INTEGER NOT NULL,
        const_value INTEGER,
        declaration TEXT NOT NULL
      );
      CREATE TABLE methods (
        id INTEGER PRIMARY KEY AUTOINCREMENT,
        type_id INTEGER NOT NULL,
        name TEXT NOT NULL,
        is_static INTEGER NOT NULL,
        is_private INTEGER NOT NULL,
        param_count INTEGER NOT NULL,
        rva INTEGER,
        rva_hex TEXT,
        file_offset INTEGER,
        va INTEGER,
        va_hex TEXT,
        slot INTEGER,
        declaration TEXT NOT NULL
      );
      CREATE TABLE script_methods (
        id INTEGER PRIMARY KEY AUTOINCREMENT,
        rva INTEGER NOT NULL,
        rva_hex TEXT NOT NULL,
        va INTEGER NOT NULL,
        va_hex TEXT NOT NULL,
        name TEXT NOT NULL,
        signature TEXT NOT NULL,
        type_signature TEXT NOT NULL
      );
      CREATE TABLE strings (
        id INTEGER PRIMARY KEY,
        rva INTEGER NOT NULL,
        rva_hex TEXT NOT NULL,
        va INTEGER NOT NULL,
        va_hex TEXT NOT NULL,
        value TEXT NOT NULL
      );
      CREATE VIRTUAL TABLE fts_strings USING fts5(value, content='strings', content_rowid='id');

      INSERT INTO types (id, image, namespace, name, kind, enclosing_type_id, enum_underlying_nbytes, declaration) VALUES
        (2, 'Assembly-CSharp.dll', 'Game.World', 'DoorController', 'class', NULL, NULL, 'public class DoorController : MonoBehaviour'),
        (1, 'Assembly-CSharp.dll', 'Game.World', 'DoorController.SoundState', 'enum', 2, 4, 'public enum DoorController.SoundState'),
        (3, 'Assembly-CSharp.dll', 'Game.Save', 'SerializableMap<TKey, TVal>', 'class', NULL, NULL, 'public abstract class SerializableMap<TKey, TVal>'),
        (4, 'Example.Plugin.dll', 'Example.Plugin', 'Shims', 'class', NULL, NULL, 'public static class Shims'),
        (5, 'Assembly-CSharp.dll', 'Game.Save', 'PairBox<TKey, TVal>', 'class', NULL, NULL, 'public class PairBox<TKey, TVal>');

      INSERT INTO methods (type_id, name, is_static, is_private, param_count, rva, rva_hex, file_offset, va, va_hex, slot, declaration) VALUES
        (2, 'Open', 0, 0, 0, 4096, '0x1000', 1024, 6442455040, '0x180001000', NULL, 'public void Open()'),
        (5, 'Clear', 0, 0, 0, 8320, '0x2080', 2080, 6442459264, '0x180002080', NULL, 'public void Clear()');

      INSERT INTO script_methods (rva, rva_hex, va, va_hex, name, signature, type_signature) VALUES
        (8192, '0x2000', 6442459136, '0x180002000', 'Game.Save.SerializableMap<long, object>$$OnBeforeSerialize', '', ''),
        (8256, '0x2040', 6442459200, '0x180002040', 'Game.Save.SerializableMap<long, object>$$OnAfterDeserialize', '', ''),
        (65536, '0x10000', 6442516480, '0x180010000', 'Example.Plugin.Shims$$FindObjectOfType<object>', '', ''),
        (65648, '0x10070', 6442516592, '0x180010070', 'Example.Plugin.Shims$$FindObjectsOfType<object>', '', '');

      INSERT INTO strings VALUES (1, 16384, '0x4000', 6442467328, '0x180004000', 'door_opened');
      INSERT INTO fts_strings(fts_strings) VALUES ('rebuild');
    `);
  }

  {
    using db = new DatabaseSync(unityDatabase);
    db.exec(`
      CREATE TABLE v_monobehaviours (
        container_path TEXT NOT NULL,
        hierarchy_path TEXT NOT NULL,
        script_name TEXT,
        yaml_body TEXT
      );

      INSERT INTO v_monobehaviours VALUES (
        'Assets/Prefabs/Door.prefab',
        'DoorRoot/Trigger',
        'Game.World.DoorController',
        'MonoBehaviour:\n  m_Enabled: 1\n  openSpeed: 2.5\n'
      );
    `);
  }

  return {
    layout: { il2cppDatabase, unityDatabase, sourceRoot },
    cleanup: () => Deno.remove(root, { recursive: true }),
  };
}

Deno.test("asset lookup reads MonoBehaviour bindings from the Unity index", async () => {
  const fixture = await createSyntheticEvidence();
  try {
    using evidence = openEvidence(fixture.layout);
    const compResult = await evidence.lookup("asset", ["DoorController"]);
    assertMatch(compResult, /MonoBehaviour Game\.World\.DoorController in Assets\/Prefabs\/Door\.prefab/);
    assertMatch(compResult, /openSpeed: 2\.5/);
  } finally {
    await fixture.cleanup();
  }
});

Deno.test("createTypeRowsResolver resolves top-level and nested types via enclosing_type_id", async () => {
  const fixture = await createSyntheticEvidence();
  try {
    using database = new DatabaseSync(fixture.layout.il2cppDatabase, { readOnly: true });
    const resolver = createTypeRowsResolver(database);

    const outer = resolver.resolveExact("Game.World.DoorController", "Assembly-CSharp.dll");
    assertExists(outer);
    assertEquals(outer.namespace, "Game.World");
    assertEquals(outer.name, "DoorController");

    const nested = resolver.resolveExact("Game.World.DoorController.SoundState", "Assembly-CSharp.dll");
    assertExists(nested);
    assertEquals(nested.namespace, "Game.World");
    assertEquals(nested.name, "DoorController.SoundState");

    const rows = resolver.getTypeRows("Game.World.DoorController", "Assembly-CSharp.dll");
    assertEquals(rows.map((r) => r.name), ["DoorController", "DoorController.SoundState"]);
  } finally {
    await fixture.cleanup();
  }
});

Deno.test("getMethodAddresses resolves closed script_methods for open generic types", async () => {
  const fixture = await createSyntheticEvidence();
  try {
    using evidence = openEvidence(fixture.layout);
    const fullType = "Game.Save.SerializableMap<TKey, TVal>";
    const all = evidence.getMethodAddresses(fullType);
    assertEquals(all.length, 2);
    const filtered = evidence.getMethodAddresses(fullType, "OnBeforeSerialize");
    assertEquals(filtered.length, 1);
    assertMatch(filtered[0].label, /SerializableMap<.*>\$\$OnBeforeSerialize/);

    const clear = evidence.getMethodAddresses("Game.Save.PairBox<TKey, TVal>", "Clear");
    assertEquals(clear.length, 1);
    assertMatch(clear[0].label, /^PairBox<TKey, TVal> :: public void Clear\(\)$/);
  } finally {
    await fixture.cleanup();
  }
});

Deno.test("IL2CPP string lookup falls back to LIKE for mid-token substrings and punctuation", async () => {
  const fixture = await createSyntheticEvidence();
  try {
    using evidence = openEvidence(fixture.layout);
    const substringResult = await evidence.lookup("string", ["opened"]);
    assertMatch(substringResult, /StringLiteral_1 .*door_opened/);
    const punctResult = await evidence.lookup("string", ["_opened"]);
    assertMatch(punctResult, /StringLiteral_1 .*door_opened/);
  } finally {
    await fixture.cleanup();
  }
});

Deno.test("getMethodAddresses resolves closed script_methods for non-generic types with only generic methods", async () => {
  const fixture = await createSyntheticEvidence();
  try {
    using evidence = openEvidence({ ...fixture.layout, assembly: "Example.Plugin" });
    const fullType = "Example.Plugin.Shims";
    const all = evidence.getMethodAddresses(fullType);
    assertEquals(all.map(({ ea }) => ea), ["0x180010000", "0x180010070"]);

    const filtered = evidence.getMethodAddresses(fullType, "FindObjectsOfType");
    assertEquals(filtered.length, 1);
    assertEquals(filtered[0].ea, "0x180010070");
    assertMatch(filtered[0].label, /Example\.Plugin\.Shims\$\$FindObjectsOfType</);
  } finally {
    await fixture.cleanup();
  }
});

Deno.test("summarizeBindings deduplicates prefab Buttons, lookup deduplicates exact qualified types, and nested methods use structured names", async () => {
  const fixture = await createSyntheticEvidence();
  try {
    {
      using db = new DatabaseSync(fixture.layout.unityDatabase);
      db.exec(`
        INSERT INTO v_monobehaviours VALUES
          ('Assets/Prefabs/Door.prefab', 'DoorRoot/Secondary', 'Game.World.DoorController', 'MonoBehaviour:\n  openSpeed: 5\n'),
          ('Assets/Prefabs/Door.prefab', 'DoorRoot/OpenButton', 'UnityEngine.UI.Button', 'MonoBehaviour:\n  m_MethodName: OpenDoor\n');
      `);
    }
    {
      using db = new DatabaseSync(fixture.layout.il2cppDatabase);
      db.exec(`
        INSERT INTO types (id, image, namespace, name, kind, enclosing_type_id, enum_underlying_nbytes, declaration) VALUES
          (6, 'Assembly-CSharp.dll', 'Game.World', 'DoorControllerModule', 'class', NULL, NULL, 'public class DoorControllerModule'),
          (7, 'Assembly-CSharp.dll', 'Game.World', 'DoorController.<Run>d__1', 'class', 2, NULL, 'private sealed class DoorController.<Run>d__1 : IEnumerator<object>');
        INSERT INTO methods (type_id, name, is_static, is_private, param_count, rva, rva_hex, file_offset, va, va_hex, slot, declaration) VALUES
          (7, 'System.Collections.Generic.IEnumerator<System.Object>.get_Current', 0, 1, 0, 9000, '0x2328', 2328, 6442459944, '0x180002328', NULL, 'private object System.Collections.Generic.IEnumerator<System.Object>.get_Current()');
      `);
    }

    using evidence = openEvidence(fixture.layout);

    // 1. Prefab [Button] list appears once per container_path even with multiple component occurrences
    const summary = evidence.summarize("Game.World.DoorController").join("\n");
    assertEquals(summary.match(/\[Button\] DoorRoot\/OpenButton -> OpenDoor\(\)/g)?.length, 1);

    // 2. Explicit generic interface implementation preserves method name after '<...>'
    assertMatch(summary, /\[0x2328\] System\.Collections\.Generic\.IEnumerator<System\.Object>\.get_Current/);

    // 3. Qualified exact lookup does not pull unrelated substring matches, and duplicate queries are deduplicated
    const qualified = await evidence.lookup("type", ["Game.World.DoorController", "Game.World.DoorController"]);
    assertEquals(qualified.match(/^Game\.World\.DoorController \(Assembly-CSharp\.dll\) —/gm)?.length, 1);
    assertEquals(qualified.includes("DoorControllerModule"), false);
  } finally {
    await fixture.cleanup();
  }
});

Deno.test("Unity YAML preserves nested m_Name and multiple Button callbacks; generic splitters handle nested angle brackets", async () => {
  const fixture = await createSyntheticEvidence();
  try {
    {
      using db = new DatabaseSync(fixture.layout.unityDatabase);
      db.exec(`
        DELETE FROM v_monobehaviours;
        INSERT INTO v_monobehaviours VALUES
          (
            'Assets/Prefabs/Door.prefab',
            'DoorRoot/Trigger',
            'Game.World.DoorController',
            'MonoBehaviour:\n  m_Name: IgnoredTopLevel\n  slots:\n  - m_Name: NestedKeyCard\n    requiredCount: 1\n'
          ),
          (
            'Assets/Prefabs/Door.prefab',
            'DoorRoot/MultiButton',
            'UnityEngine.UI.Button',
            'MonoBehaviour:\n  m_OnClick:\n    m_PersistentCalls:\n      m_Calls:\n      - m_MethodName: \n        m_Mode: 1\n      - m_MethodName: OpenDoor\n        m_Mode: 1\n      - m_MethodName: PlayChime\n        m_Mode: 1\n'
          );
      `);
    }
    {
      using db = new DatabaseSync(fixture.layout.il2cppDatabase);
      db.exec(`
        INSERT INTO methods (type_id, name, is_static, is_private, param_count, rva, rva_hex, file_offset, va, va_hex, slot, declaration) VALUES
          (6, 'Noop', 0, 0, 0, 4096, '0x1000', 1024, 6442455040, '0x180001000', NULL, 'public void Noop()'),
          (6, 'NoopHex', 0, 0, 0, 43792, '0xAB10', 1024, 6442494736, '0x18000AB10', NULL, 'public void NoopHex()');
      `);
    }

    using evidence = openEvidence(fixture.layout);
    const summary = evidence.summarize("Game.World.DoorController").join("\n");
    assertEquals(summary.includes("IgnoredTopLevel"), false);
    assertMatch(summary, /m_Name: NestedKeyCard/);
    assertMatch(summary, /\[Button\] DoorRoot\/MultiButton -> OpenDoor\(\)/);
    assertMatch(summary, /\[Button\] DoorRoot\/MultiButton -> PlayChime\(\)/);
    assertEquals(summary.includes("m_Mode"), false);

    assertEquals(evidence.isSharedAddress("Game.World.DoorController", 0x180001000), true);
    assertEquals(evidence.isSharedAddress("Game.World.DoorController", 0x18000ab10), true);
    assertEquals(evidence.isSharedAddress("Game.Save.PairBox<TKey, TVal>", 0x180002080), false);
    assertEquals(stripGenericArguments("Game.Save.Box<List<Pair<int, string>>>"), "Game.Save.Box");
    assertEquals(parseFullType("Game.Save.Box<System.Collections.List<T>>"), [
      "Game",
      "Save",
      "Box<System.Collections.List<T>>",
    ]);
    assertEquals(splitLookupQuery("type", "PairBox<TKey, TVal>, DoorController"), [
      "PairBox<TKey, TVal>",
      " DoorController",
    ]);
  } finally {
    await fixture.cleanup();
  }
});
