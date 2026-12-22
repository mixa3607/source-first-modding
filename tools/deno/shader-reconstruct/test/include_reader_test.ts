import { assertEquals, assertStringIncludes } from "@std/assert";
import { join } from "@std/path";
import { readUnityIncludeFile, resolveSafeIncludeFile, resolveUnityIncludeDirs } from "../include_reader.ts";

Deno.test("include_reader allows CGIncludes and RP packages but blocks traversal, symlinks, and non-includes", async () => {
  const tmp = await Deno.makeTempDir({ prefix: "sfm-inc-test-" });
  try {
    const cgDir = join(tmp, "Unity", "Editor", "Data", "CGIncludes");
    const urpDir = join(tmp, "Project", "Library", "PackageCache", "com.unity.render-pipelines.universal@14.0.11");
    const userPkgDir = join(tmp, "Project", "Packages", "com.game.secret");
    const secretFile = join(tmp, "secret.cginc");
    await Deno.mkdir(cgDir, { recursive: true });
    await Deno.mkdir(join(urpDir, "ShaderLibrary"), { recursive: true });
    await Deno.mkdir(userPkgDir, { recursive: true });

    await Deno.writeTextFile(join(cgDir, "UnityCG.cginc"), "line1\nline2\nline3\n");
    await Deno.writeTextFile(join(cgDir, "not_shader.txt"), "forbidden\n");
    await Deno.writeTextFile(join(urpDir, "ShaderLibrary", "Core.hlsl"), "// URP Core\n");
    await Deno.writeTextFile(join(userPkgDir, "Hidden.cginc"), "// Game private\n");
    await Deno.writeTextFile(secretFile, "// Outside root\n");
    await Deno.symlink(secretFile, join(cgDir, "escape.cginc"));

    const roots = await resolveUnityIncludeDirs(join(tmp, "Unity"), join(tmp, "Project"));

    const okCg = await resolveSafeIncludeFile("UnityCG.cginc", roots);
    assertEquals(okCg.ok, true);

    const okPkg = await resolveSafeIncludeFile(
      "Packages/com.unity.render-pipelines.universal/ShaderLibrary/Core.hlsl",
      roots,
    );
    assertEquals(okPkg.ok, true);

    const paged = await readUnityIncludeFile("UnityCG.cginc", 2, 2, roots);
    assertStringIncludes(paged, "2: line2");
    assertStringIncludes(paged, "3: line3");

    const blockedTraversal = await resolveSafeIncludeFile("../secret.cginc", roots);
    assertEquals(blockedTraversal.ok, false);

    const blockedSymlink = await resolveSafeIncludeFile("escape.cginc", roots);
    assertEquals(blockedSymlink.ok, false);

    const blockedExt = await resolveSafeIncludeFile("not_shader.txt", roots);
    assertEquals(blockedExt.ok, false);

    const blockedNonUnityPkg = await resolveSafeIncludeFile("Packages/com.game.secret/Hidden.cginc", roots);
    assertEquals(blockedNonUnityPkg.ok, false);
  } finally {
    await Deno.remove(tmp, { recursive: true });
  }
});
