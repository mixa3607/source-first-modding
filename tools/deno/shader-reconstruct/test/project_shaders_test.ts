import { assertEquals, assertExists } from "@std/assert";
import { join } from "@std/path";
import { findRepoRoot } from "../../lib/paths.ts";
import {
  findProjectShaderTarget,
  readStaleShaderIfPresent,
  resolveStaleDir,
  writeShaderOverride,
} from "../overrides.ts";
import { scanProjectShaders } from "../sfm_shader.ts";

Deno.test("scanProjectShaders via Sfm.Tools discovers dummy shaders with meta GUIDs and resolves guid -> path -> name", async () => {
  const repoRoot = await findRepoRoot(import.meta.dirname!);
  const tmp = await Deno.makeTempDir({ prefix: "sfm-proj-shaders-" });
  try {
    const shaderDir = join(tmp, "Assets", "Shader");
    const resDir = join(tmp, "Assets", "Resources");
    await Deno.mkdir(shaderDir, { recursive: true });
    await Deno.mkdir(resDir, { recursive: true });

    await Deno.writeTextFile(
      join(shaderDir, "FX_Censor.shader"),
      'Shader "FX/Censor" {\n  // DummyShader\n}\n',
    );
    await Deno.writeTextFile(
      join(shaderDir, "FX_Censor.shader.meta"),
      "fileFormatVersion: 2\nguid: 24c254f78969bcdb7cb7cf7c2863c705\n",
    );
    await Deno.writeTextFile(
      join(resDir, "Real.shader"),
      'Shader "Custom/Real" {\n  SubShader { Pass {} }\n}\n',
    );
    await Deno.writeTextFile(
      join(resDir, "Real.shader.meta"),
      "fileFormatVersion: 2\nguid: aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa\n",
    );

    const scan = await scanProjectShaders({ repoRoot, projectDir: tmp });
    assertEquals(scan.shaders.length, 2);
    assertEquals(scan.dummyShaderNames, ["FX/Censor"]);

    const dummies = scan.shaders.filter((s) => s.isDummy);
    assertEquals(dummies.length, 1);
    assertEquals(dummies[0].shaderName, "FX/Censor");
    assertEquals(dummies[0].guid, "24c254f78969bcdb7cb7cf7c2863c705");
    assertEquals(dummies[0].assetPath, "Assets/Shader/FX_Censor.shader");

    const byGuid = findProjectShaderTarget(scan.shaders, {
      guid: "24c254f78969bcdb7cb7cf7c2863c705",
      assetPath: "Assets/Shader/WrongPath.shader",
      shaderName: "Wrong/Name",
    });
    assertExists(byGuid);
    assertEquals(byGuid.assetPath, "Assets/Shader/FX_Censor.shader");

    const byName = findProjectShaderTarget(scan.shaders, {
      guid: null,
      assetPath: null,
      shaderName: "Custom/Real",
    });
    assertExists(byName);
    assertEquals(byName.assetPath, "Assets/Resources/Real.shader");

    // Duplicate ShaderLab names must NOT match by name alone (T-19).
    const ambiguous = findProjectShaderTarget(
      [
        {
          shaderName: "Custom/Dup",
          assetPath: "Assets/Shader/Custom_Dup.shader",
          fullPath: "/tmp/Custom_Dup.shader",
          guid: "11111111111111111111111111111111",
          isDummy: true,
        },
        {
          shaderName: "Custom/Dup",
          assetPath: "Assets/Shader/Custom_Dup_0.shader",
          fullPath: "/tmp/Custom_Dup_0.shader",
          guid: "22222222222222222222222222222222",
          isDummy: true,
        },
      ],
      { guid: null, assetPath: null, shaderName: "Custom/Dup" },
    );
    assertEquals(ambiguous, null);
  } finally {
    await Deno.remove(tmp, { recursive: true });
  }
});

Deno.test("writeShaderOverride writes shader + sidecar JSON and clears matching stale files", async () => {
  const tmp = await Deno.makeTempDir({ prefix: "sfm-shader-override-" });
  try {
    const overridesDir = join(tmp, "reconstructed-shaders", "overrides");
    const staleDir = resolveStaleDir(overridesDir);
    await Deno.mkdir(staleDir, { recursive: true });
    await Deno.writeTextFile(join(staleDir, "FX__Censor.shader"), "// old version\n");
    await Deno.writeTextFile(join(staleDir, "FX__Censor.json"), "{}\n");

    const prev = await readStaleShaderIfPresent(overridesDir, "FX__Censor");
    assertEquals(prev, "// old version\n");

    const written = await writeShaderOverride({
      overridesDir,
      slug: "FX__Censor",
      shaderText: 'Shader "FX/Censor" { SubShader { Pass {} } }\n',
      sidecar: {
        shaderName: "FX/Censor",
        slug: "FX__Censor",
        guid: "24c254f78969bcdb7cb7cf7c2863c705",
        assetPath: "Assets/Shader/FX_Censor.shader",
        sourceSha256: "abc123",
        model: "opencode-go/deepseek-v4.1-flash#low",
        run: "20261222-160000",
        verifiedAt: "2026-12-22T16:00:00Z",
      },
    });

    assertEquals(await Deno.readTextFile(written.shaderPath), 'Shader "FX/Censor" { SubShader { Pass {} } }\n');
    const parsed = JSON.parse(await Deno.readTextFile(written.sidecarPath));
    assertEquals(parsed.shaderName, "FX/Censor");
    assertEquals(parsed.sourceSha256, "abc123");
    assertEquals(await readStaleShaderIfPresent(overridesDir, "FX__Censor"), null);
  } finally {
    await Deno.remove(tmp, { recursive: true });
  }
});
