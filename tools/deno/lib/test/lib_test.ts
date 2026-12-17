import { assert, assertEquals, assertRejects } from "@std/assert";
import { join, resolve } from "@std/path";
import { z } from "zod";
import { memoizeAsync } from "../cache.ts";
import { runWithSlots, Semaphore } from "../concurrency.ts";
import {
  loadRepoToolConfigWithRoot,
  mergeConfigLayers,
  parseOverrideValue,
  readSettingsFile,
  validateSettings,
} from "../config.ts";
import { assertFileExists, assertFileWithin, createExclusiveDir, sanitizeName, writeNewText } from "../paths.ts";

Deno.test("mergeConfigLayers resolves paths per layer, supports repeatable profiles, null, and array indexing", async () => {
  const root = await Deno.makeTempDir({ prefix: "deno-lib-config-" });
  const baseDir = join(root, "base");
  const profileDir = join(root, "profiles");
  await Deno.mkdir(baseDir);
  await Deno.mkdir(profileDir);
  try {
    const basePath = join(baseDir, "appsettings.yaml");
    const firstProfile = join(profileDir, "first.yaml");
    const secondProfile = join(profileDir, "second.json");
    await Deno.writeTextFile(
      basePath,
      "dataPath: data.db\noutputPath: out\noptional: keep\ntypes: [A.One, A.Two]\n",
    );
    await Deno.writeTextFile(firstProfile, "outputPath: custom-out\n");
    await Deno.writeTextFile(secondProfile, JSON.stringify({ optional: "from-second" }));

    const schema = z.strictObject({
      dataPath: z.string(),
      outputPath: z.string(),
      optional: z.string().nullable(),
      types: z.array(z.string()),
    });
    const anchors = { dataPath: root, outputPath: baseDir };

    const merged = await mergeConfigLayers(
      await readSettingsFile(basePath),
      anchors,
      [firstProfile, secondProfile],
      [
        ["optional", parseOverrideValue("null")],
        ["types[0]", "B.Zero"],
        ["types[2]", "B.Two"],
      ],
    );
    const config = validateSettings(schema, merged);

    assertEquals(config.dataPath, join(root, "data.db"));
    assertEquals(config.outputPath, join(profileDir, "custom-out"));
    assertEquals(config.optional, null);
    assertEquals(config.types, ["B.Zero", "A.Two", "B.Two"]);

    const overridden = validateSettings(
      schema,
      await mergeConfigLayers(
        await readSettingsFile(basePath),
        anchors,
        undefined,
        [
          ["dataPath", "relative-override.db"],
          ["types", parseOverrideValue("[C.Only]")],
        ],
      ),
    );
    assertEquals(overridden.dataPath, resolve(Deno.cwd(), "relative-override.db"));
    assertEquals(overridden.outputPath, join(baseDir, "out"));
    assertEquals(overridden.types, ["C.Only"]);

    await assertRejects(
      async () =>
        await mergeConfigLayers(
          await readSettingsFile(basePath),
          {},
          undefined,
          [["__proto__.polluted", true]],
        ),
      Error,
    );
  } finally {
    await Deno.remove(root, { recursive: true });
  }
});

Deno.test("loadRepoToolConfigWithRoot loads layered repo config via Sfm.Tools and applies profile/override layers", async () => {
  const root = await Deno.makeTempDir({ prefix: "deno-lib-repo-config-" });
  try {
    const profilePath = join(root, "override.yaml");
    await Deno.writeTextFile(profilePath, "classPolish:\n  steps: 9\n");

    const schema = z.object({
      game: z.object({ name: z.string().min(1), unityVersion: z.string().min(1) }),
      datasets: z.object({ reconstructedRoot: z.string().min(1) }),
      classPolish: z.object({ steps: z.number().int().positive(), concurrency: z.number().int().positive() }),
    });

    const loaded = await loadRepoToolConfigWithRoot({
      tool: "class-polish",
      startDirectory: import.meta.dirname!,
      profiles: [profilePath],
      overrides: [["classPolish.concurrency", 3]],
      schema,
      pathAnchors: (repoRoot) => ({ "datasets.reconstructedRoot": repoRoot }),
    });

    assert(loaded.repoRoot.length > 0);
    assert(loaded.config.datasets.reconstructedRoot.startsWith(loaded.repoRoot));
    assertEquals(loaded.config.classPolish.steps, 9);
    assertEquals(loaded.config.classPolish.concurrency, 3);
  } finally {
    await Deno.remove(root, { recursive: true });
  }
});

Deno.test("assertFileWithin blocks symlinks and escaping paths while assertFileExists allows symlinks", async () => {
  const root = await Deno.makeTempDir({ prefix: "deno-lib-paths-" });
  const inside = join(root, "inside");
  const outside = join(root, "outside");
  await Deno.mkdir(inside);
  await Deno.mkdir(outside);
  try {
    const insideFile = join(inside, "good.txt");
    const outsideFile = join(outside, "secret.txt");
    const symlinkFile = join(inside, "link.txt");
    await Deno.writeTextFile(insideFile, "ok");
    await Deno.writeTextFile(outsideFile, "secret");
    await Deno.symlink(outsideFile, symlinkFile);

    await assertFileExists(symlinkFile);
    assertEquals(await assertFileWithin(inside, insideFile), await Deno.realPath(insideFile));
    await assertRejects(() => assertFileWithin(inside, symlinkFile), Error);
    await assertRejects(() => assertFileWithin(inside, outsideFile), Error);
    await assertRejects(() => assertFileWithin(inside, join(inside, "../outside/secret.txt")), Error);
  } finally {
    await Deno.remove(root, { recursive: true });
  }
});

Deno.test("memoizeAsync evicts rejected promises and caches resolved values", async () => {
  let calls = 0;
  const load = memoizeAsync(async (key: string) => {
    calls++;
    await Promise.resolve();
    if (calls === 1) throw new Error(`transient failure for ${key}`);
    return `ok:${key}:${calls}`;
  }, (key) => key);

  await assertRejects(() => load("a"), Error, "transient failure");
  assertEquals(await load("a"), "ok:a:2");
  assertEquals(await load("a"), "ok:a:2");
  assertEquals(calls, 2);
});

Deno.test("mergeConfigLayers resolves path anchors inside arrays of objects per layer", async () => {
  const root = await Deno.makeTempDir({ prefix: "deno-lib-array-anchors-" });
  const baseDir = join(root, "base");
  const profileDir = join(root, "profiles");
  await Deno.mkdir(baseDir);
  await Deno.mkdir(profileDir);
  try {
    const basePath = join(baseDir, "base.yaml");
    const profilePath = join(profileDir, "override.yaml");
    await Deno.writeTextFile(basePath, "plugins:\n  - source: vendor/base.dll\n");
    await Deno.writeTextFile(profilePath, "plugins:\n  - source: local/custom.dll\n");

    const schema = z.strictObject({
      plugins: z.array(z.strictObject({ source: z.string() })),
    });
    const resolved = validateSettings(
      schema,
      await mergeConfigLayers(
        await readSettingsFile(basePath),
        { "plugins.*.source": baseDir },
        [profilePath],
      ),
    );
    assertEquals(resolved.plugins[0].source, join(profileDir, "local/custom.dll"));
  } finally {
    await Deno.remove(root, { recursive: true });
  }
});

Deno.test("createExclusiveDir and writeNewText refuse overwrites and escaping directory names", async () => {
  const root = await Deno.makeTempDir({ prefix: "deno-lib-exclusive-" });
  try {
    const batch = await createExclusiveDir(root, "batch");
    await writeNewText(join(batch, "summary.json"), "first");
    await assertRejects(() => createExclusiveDir(root, "batch"), Deno.errors.AlreadyExists);
    await assertRejects(() => writeNewText(join(batch, "summary.json"), "second"), Deno.errors.AlreadyExists);
    assertEquals(await Deno.readTextFile(join(batch, "summary.json")), "first");
    await assertRejects(() => createExclusiveDir(root, "../escape"), Error);
    await assertRejects(() => createExclusiveDir(root, "a/b"), Error);
  } finally {
    await Deno.remove(root, { recursive: true });
  }
  assertEquals(sanitizeName("Namespace.Type<T>"), "Namespace.Type_T");
});

Deno.test("Semaphore enforces concurrency ceiling and runWithSlots assigns exclusive slots", async () => {
  const sem = new Semaphore(2);
  let active = 0;
  let maxActive = 0;

  const activeSlots = new Set<number>();
  const seenItems: number[] = [];

  await runWithSlots(3, [0, 1, 2, 3, 4, 5], async (item, slotIndex) => {
    assertEquals(activeSlots.has(slotIndex), false);
    activeSlots.add(slotIndex);
    try {
      await sem.run(async () => {
        active++;
        maxActive = Math.max(maxActive, active);
        await new Promise((r) => setTimeout(r, 10));
        active--;
      });
      seenItems.push(item);
    } finally {
      activeSlots.delete(slotIndex);
    }
  });

  assertEquals(maxActive, 2);
  assertEquals(seenItems.sort((a, b) => a - b), [0, 1, 2, 3, 4, 5]);

  // Regression: new caller arriving synchronously during permit handoff must not exceed limit.
  const single = new Semaphore(1);
  let concurrent = 0;
  let peak = 0;
  let releaseFirst!: () => void;

  const first = single.run(async () => {
    concurrent++;
    peak = Math.max(peak, concurrent);
    await new Promise<void>((r) => {
      releaseFirst = r;
    });
    concurrent--;
  });
  const second = single.run(async () => {
    concurrent++;
    peak = Math.max(peak, concurrent);
    await new Promise((r) => setTimeout(r, 10));
    concurrent--;
  });
  releaseFirst();
  await first;
  const bargeIn = single.run(async () => {
    concurrent++;
    peak = Math.max(peak, concurrent);
    await new Promise((r) => setTimeout(r, 10));
    concurrent--;
  });
  await Promise.all([second, bargeIn]);
  assertEquals(peak, 1);
});
