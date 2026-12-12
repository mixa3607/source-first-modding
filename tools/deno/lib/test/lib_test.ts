import { assertEquals, assertRejects } from "@std/assert";
import { join, resolve } from "@std/path";
import { z } from "zod";
import { memoizeAsync } from "../cache.ts";
import { loadLayeredConfig, parseOverrideValue } from "../config.ts";
import { assertFileExists, assertFileWithin } from "../paths.ts";

Deno.test("loadLayeredConfig resolves paths per layer, supports repeatable profiles, null, and array indexing", async () => {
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

    const config = await loadLayeredConfig({
      basePath,
      profiles: [firstProfile, secondProfile],
      overrides: [
        ["optional", parseOverrideValue("null")],
        ["types[0]", "B.Zero"],
        ["types[2]", "B.Two"],
      ],
      schema,
      pathAnchors: {
        dataPath: root,
        outputPath: baseDir,
      },
    });

    assertEquals(config.dataPath, join(root, "data.db"));
    assertEquals(config.outputPath, join(profileDir, "custom-out"));
    assertEquals(config.optional, null);
    assertEquals(config.types, ["B.Zero", "A.Two", "B.Two"]);

    const overridden = await loadLayeredConfig({
      basePath,
      overrides: [
        ["dataPath", "relative-override.db"],
        ["types", parseOverrideValue("[C.Only]")],
      ],
      schema,
      pathAnchors: { dataPath: root, outputPath: baseDir },
    });
    assertEquals(overridden.dataPath, resolve(Deno.cwd(), "relative-override.db"));
    assertEquals(overridden.outputPath, join(baseDir, "out"));
    assertEquals(overridden.types, ["C.Only"]);

    await assertRejects(
      () =>
        loadLayeredConfig({
          basePath,
          overrides: [["__proto__.polluted", true]],
          schema,
        }),
      Error,
    );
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

Deno.test("loadLayeredConfig resolves path anchors inside arrays of objects per layer", async () => {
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
    const resolved = await loadLayeredConfig({
      basePath,
      profiles: [profilePath],
      schema,
      pathAnchors: { "plugins.*.source": baseDir },
    });
    assertEquals(resolved.plugins[0].source, join(profileDir, "local/custom.dll"));
  } finally {
    await Deno.remove(root, { recursive: true });
  }
});
