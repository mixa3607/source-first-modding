import { assertEquals, assertMatch, assertRejects } from "@std/assert";
import { ensureDir } from "@std/fs/ensure-dir";
import { join, resolve } from "@std/path";
import { parse as parseYaml } from "@std/yaml";
import { bootstrapSectionSchema } from "../config.ts";
import {
  compileExcludeMatchers,
  deterministicGuid,
  ensureFolderMetaTree,
  ensureUrpProjectSettings,
  exists,
  isExcluded,
  patchManifestJson,
  removePluginAndMeta,
} from "../fs_ops.ts";
import { unpackUnityPackage } from "../package_resources.ts";
import {
  ensureSpritePackageInManifest,
  fixOggMetaQuality,
  patchProjectSettingsForRgbmLightmaps,
} from "../project_fixes.ts";

Deno.test("deterministicGuid produces stable 32-char lowercase hex GUIDs", async () => {
  const first = await deterministicGuid("sfm-cs:Assets/Scripts/Game.StateMachine/State.cs");
  const second = await deterministicGuid("sfm-cs:Assets/Scripts/Game.StateMachine/State.cs");
  const other = await deterministicGuid("sfm-cs:Assets/Scripts/Game.StateMachine/Condition.cs");
  assertEquals(first, second);
  assertMatch(first, /^[0-9a-f]{32}$/);
  assertEquals(first === other, false);
});

Deno.test("compileExcludeMatchers filters generated Cpp2IL and build artifacts", () => {
  const matchers = compileExcludeMatchers(["Cpp2ILInjected/**", "*.csproj", "bin/**", "obj/**"]);
  assertEquals(isExcluded("Cpp2ILInjected/Cpp2ILHelpers.cs", matchers), true);
  assertEquals(isExcluded("Assembly-CSharp.csproj", matchers), true);
  assertEquals(isExcluded("bin/Debug/net10.0/Assembly-CSharp.dll", matchers), true);
  assertEquals(isExcluded("obj/project.assets.json", matchers), true);
  assertEquals(isExcluded("SfmReconstructionAttribute.cs", matchers), false);
  assertEquals(isExcluded("Game/Pool/PoolSO.cs", matchers), false);
});

Deno.test("patchManifestJson merges pinned UPM packages while preserving built-in modules", async () => {
  const temp = await Deno.makeTempDir({ prefix: "sfm-bootstrap-manifest-" });
  try {
    const exportedDir = join(temp, "exported");
    const targetDir = join(temp, "target");
    await ensureDir(join(exportedDir, "Packages"));
    await ensureDir(join(targetDir, "Packages"));
    await Deno.writeTextFile(
      join(exportedDir, "Packages", "manifest.json"),
      JSON.stringify({ dependencies: { "com.unity.modules.ui": "1.0.0" } }, null, 2),
    );

    const dryResult = await patchManifestJson(
      targetDir,
      exportedDir,
      { "com.unity.addressables": "1.19.4", "com.unity.cinemachine": "2.7.8" },
      true,
    );
    assertEquals(dryResult, { configured: 2, updated: 2 });

    const applyResult = await patchManifestJson(
      targetDir,
      exportedDir,
      { "com.unity.addressables": "1.19.4", "com.unity.cinemachine": "2.7.8" },
      false,
    );
    assertEquals(applyResult, { configured: 2, updated: 2 });

    const written = JSON.parse(await Deno.readTextFile(join(targetDir, "Packages", "manifest.json")));
    assertEquals(written.dependencies, {
      "com.unity.addressables": "1.19.4",
      "com.unity.cinemachine": "2.7.8",
      "com.unity.modules.ui": "1.0.0",
    });

    const second = await patchManifestJson(
      targetDir,
      exportedDir,
      { "com.unity.addressables": "1.19.4", "com.unity.cinemachine": "2.7.8" },
      false,
    );
    assertEquals(second, { configured: 2, updated: 0 });
  } finally {
    await Deno.remove(temp, { recursive: true });
  }
});

Deno.test("ensureFolderMetaTree and removePluginAndMeta handle Assets folder metas and stub deletion", async () => {
  const temp = await Deno.makeTempDir({ prefix: "sfm-bootstrap-meta-" });
  try {
    const leaf = join(temp, "Assets", "Scripts", "Game.StateMachine");
    await ensureDir(leaf);
    await ensureFolderMetaTree(temp, leaf, false);

    const meta = await Deno.readTextFile(`${leaf}.meta`);
    assertMatch(meta, /folderAsset: yes/);
    assertMatch(meta, /guid: [0-9a-f]{32}/);

    const pluginsDir = join(temp, "Assets", "Plugins");
    await ensureDir(pluginsDir);
    await Deno.writeTextFile(join(pluginsDir, "Stub.dll"), "");
    await Deno.writeTextFile(join(pluginsDir, "Stub.dll.meta"), "guid: 11111111111111111111111111111111\n");

    assertEquals(await removePluginAndMeta(temp, "Assets/Plugins/Stub.dll", true), true);
    assertEquals(await removePluginAndMeta(temp, "Assets/Plugins/Stub.dll", false), true);
    assertEquals(await removePluginAndMeta(temp, "Assets/Plugins/Stub.dll", false), false);
  } finally {
    await Deno.remove(temp, { recursive: true });
  }
});

async function buildSyntheticTarGz(
  entries: Array<{ name: string; content: string | Uint8Array }>,
): Promise<Uint8Array> {
  const encoder = new TextEncoder();
  const blocks: Uint8Array[] = [];

  for (const entry of entries) {
    const data = typeof entry.content === "string" ? encoder.encode(entry.content) : entry.content;
    const header = new Uint8Array(512);
    header.set(encoder.encode(entry.name).subarray(0, 100), 0);
    header.set(encoder.encode("0000644\0"), 100);
    header.set(encoder.encode("0000000\0"), 108);
    header.set(encoder.encode("0000000\0"), 116);
    header.set(encoder.encode(`${data.length.toString(8).padStart(11, "0")}\0`), 124);
    header.set(encoder.encode("00000000000\0"), 136);
    header.fill(0x20, 148, 156);
    header[156] = 0x30; // '0' regular file
    header.set(encoder.encode("ustar\0"), 257);
    header.set(encoder.encode("00"), 263);

    let checksum = 0;
    for (let i = 0; i < 512; i++) checksum += header[i];
    header.set(encoder.encode(`${checksum.toString(8).padStart(6, "0")}\0 `), 148);

    blocks.push(header);
    const paddedLen = Math.ceil(data.length / 512) * 512;
    const body = new Uint8Array(paddedLen);
    body.set(data, 0);
    blocks.push(body);
  }

  blocks.push(new Uint8Array(1024));
  const totalLen = blocks.reduce((acc, b) => acc + b.length, 0);
  const tar = new Uint8Array(totalLen);
  let offset = 0;
  for (const block of blocks) {
    tar.set(block, offset);
    offset += block.length;
  }

  const stream = new Blob([tar]).stream().pipeThrough(new CompressionStream("gzip"));
  return new Uint8Array(await new Response(stream).arrayBuffer());
}

Deno.test("bootstrapSectionSchema parses template defaults and explicit bootstrap options", async () => {
  const defaults = bootstrapSectionSchema.parse({ templateDir: "unity-project/template" });
  assertEquals(defaults.unpackPackageResources, []);
  assertEquals(defaults.dedupDummyShaders, false);
  assertEquals(defaults.fixSerializeRefV1, false);
  assertEquals(defaults.urpMaterialVersion, undefined);

  const repoRoot = resolve(import.meta.dirname!, "..", "..", "..", "..");
  const baseYaml = parseYaml(await Deno.readTextFile(join(import.meta.dirname!, "..", "appsettings.yaml"))) as {
    unityProjectBootstrap: Record<string, unknown>;
  };
  const templateYaml = parseYaml(
    await Deno.readTextFile(join(repoRoot, "config", "unity-project-bootstrap.yaml")),
  ) as { unityProjectBootstrap: Record<string, unknown> };

  const parsedDefaults = bootstrapSectionSchema.parse(baseYaml.unityProjectBootstrap);
  assertEquals(parsedDefaults.dedupDummyShaders, false);
  assertEquals(parsedDefaults.fixSerializeRefV1, false);
  assertEquals(parsedDefaults.urpMaterialVersion, null);
  assertEquals(parsedDefaults.unpackPackageResources, []);

  const parsedRepoConfig = bootstrapSectionSchema.parse({
    ...baseYaml.unityProjectBootstrap,
    ...templateYaml.unityProjectBootstrap,
  });
  assertEquals(typeof parsedRepoConfig.remapShaders, "boolean");

  const configured = bootstrapSectionSchema.parse({
    ...baseYaml.unityProjectBootstrap,
    primaryAssembly: null,
    localAssemblies: [
      {
        name: "Vendor.Plugin",
        sourceDir: "vendor/unity-plugins/install/local-src/Vendor.Plugin",
        destDir: "Assets/Plugins/ThirdParty/Vendor.Plugin",
        stubDll: "Assets/Plugins/Vendor.Plugin.dll",
      },
    ],
    dedupDummyShaders: true,
    fixSerializeRefV1: true,
    urpMaterialVersion: 4,
    unpackPackageResources: [
      {
        packagePrefix: "com.unity.textmeshpro@",
        unitypackageGlob: "*Essential*.unitypackage",
        includePrefix: "Assets/TextMesh Pro/Shaders",
      },
    ],
  });
  assertEquals(configured.primaryAssembly, null);
  assertEquals(configured.localAssemblies[0].sourceDir, "vendor/unity-plugins/install/local-src/Vendor.Plugin");
  assertEquals(configured.dedupDummyShaders, true);
  assertEquals(configured.fixSerializeRefV1, true);
  assertEquals(configured.urpMaterialVersion, 4);
  assertEquals(configured.unpackPackageResources, [
    {
      packagePrefix: "com.unity.textmeshpro@",
      unitypackageGlob: "*Essential*.unitypackage",
      includePrefix: "Assets/TextMesh Pro/Shaders",
    },
  ]);
});

Deno.test("unpackUnityPackage filters by includePrefix, preserves asset+meta, and rejects path traversal", async () => {
  const temp = await Deno.makeTempDir({ prefix: "sfm-bootstrap-unitypkg-" });
  try {
    const pkgPath = join(temp, "TMP Essential Resources.unitypackage");
    const targetDir = join(temp, "project");
    await ensureDir(targetDir);

    const archive = await buildSyntheticTarGz([
      { name: "aaaa1111/pathname", content: "Assets/TextMesh Pro/Shaders\n" },
      { name: "aaaa1111/asset.meta", content: "fileFormatVersion: 2\nguid: aaaa1111aaaa1111aaaa1111aaaa1111\n" },
      { name: "bbbb2222/pathname", content: "Assets/TextMesh Pro/Shaders/TMP_SDF.shader" },
      { name: "bbbb2222/asset", content: 'Shader "TextMeshPro/Distance Field" {}\n' },
      { name: "bbbb2222/asset.meta", content: "fileFormatVersion: 2\nguid: bbbb2222bbbb2222bbbb2222bbbb2222\n" },
      { name: "cccc3333/pathname", content: "Assets/TextMesh Pro/Fonts/LiberationSans.ttf" },
      { name: "cccc3333/asset", content: "font-bytes" },
      { name: "cccc3333/asset.meta", content: "fileFormatVersion: 2\nguid: cccc3333cccc3333cccc3333cccc3333\n" },
    ]);
    await Deno.writeFile(pkgPath, archive);

    const dry = await unpackUnityPackage(pkgPath, targetDir, "Assets/TextMesh Pro/Shaders", true);
    assertEquals(dry.filesWritten, 1);
    assertEquals(dry.metasWritten, 2);
    assertEquals(dry.dirsCreated, 1);
    assertEquals(await exists(join(targetDir, "Assets/TextMesh Pro/Shaders/TMP_SDF.shader")), false);

    const applied = await unpackUnityPackage(pkgPath, targetDir, "Assets/TextMesh Pro/Shaders", false);
    assertEquals(applied.filesWritten, 1);
    assertEquals(applied.metasWritten, 2);
    assertEquals(applied.dirsCreated, 1);

    assertEquals(
      await Deno.readTextFile(join(targetDir, "Assets/TextMesh Pro/Shaders/TMP_SDF.shader")),
      'Shader "TextMeshPro/Distance Field" {}\n',
    );
    assertMatch(
      await Deno.readTextFile(join(targetDir, "Assets/TextMesh Pro/Shaders/TMP_SDF.shader.meta")),
      /guid: bbbb2222bbbb2222bbbb2222bbbb2222/,
    );
    assertMatch(
      await Deno.readTextFile(join(targetDir, "Assets/TextMesh Pro/Shaders.meta")),
      /guid: aaaa1111aaaa1111aaaa1111aaaa1111/,
    );
    assertEquals(await exists(join(targetDir, "Assets/TextMesh Pro/Fonts/LiberationSans.ttf")), false);

    for (const evilPath of ["../escape.txt", "Assets/TextMesh Pro/Shaders/../../escape.txt", "/etc/passwd"]) {
      const evilPkg = join(temp, "evil.unitypackage");
      await Deno.writeFile(
        evilPkg,
        await buildSyntheticTarGz([
          { name: "deadbeef/pathname", content: evilPath },
          { name: "deadbeef/asset", content: "owned" },
        ]),
      );
      await assertRejects(
        () => unpackUnityPackage(evilPkg, targetDir, "Assets/TextMesh Pro/Shaders", false),
        Error,
        "path traversal rejected",
      );
      assertEquals(await exists(join(temp, "escape.txt")), false);
    }
  } finally {
    await Deno.remove(temp, { recursive: true });
  }
});

Deno.test("ensureUrpProjectSettings writes URPProjectSettings.asset idempotently", async () => {
  const temp = await Deno.makeTempDir({ prefix: "sfm-bootstrap-urp-" });
  try {
    const settingsPath = join(temp, "ProjectSettings", "URPProjectSettings.asset");

    assertEquals(await ensureUrpProjectSettings(temp, 4, true), true);
    assertEquals(await exists(settingsPath), false);

    assertEquals(await ensureUrpProjectSettings(temp, 4, false), true);
    const content = await Deno.readTextFile(settingsPath);
    assertMatch(content, /guid: 247994e1f5a72c2419c26a37e9334c01/);
    assertMatch(content, /m_LastMaterialVersion: 4/);

    await Deno.writeTextFile(settingsPath, `${content}# preserved\n`);
    assertEquals(await ensureUrpProjectSettings(temp, 99, false), false);
    assertMatch(await Deno.readTextFile(settingsPath), /# preserved/);
  } finally {
    await Deno.remove(temp, { recursive: true });
  }
});

Deno.test("patchProjectSettingsForRgbmLightmaps patches empty encoding quality idempotently and preserves EOL", async () => {
  const temp = await Deno.makeTempDir({ prefix: "sfm-bootstrap-rgbm-" });
  try {
    const assetsDir = join(temp, "Assets", "Scenes", "Level1");
    const settingsDir = join(temp, "ProjectSettings");
    const settingsPath = join(settingsDir, "ProjectSettings.asset");
    await ensureDir(assetsDir);
    await ensureDir(settingsDir);

    const baseSettingsLf = [
      "PlayerSettings:",
      "  mobileMTRendering: {}",
      "  m_BuildTargetGroupLightmapEncodingQuality: []",
      "  m_BuildTargetGroupLightmapSettings: []",
      "",
    ].join("\n");
    await Deno.writeTextFile(settingsPath, baseSettingsLf);

    // No RGBM lightmaps (m_LightmapFormat: 0) -> no-op
    await Deno.writeTextFile(join(assetsDir, "Lightmap-0.asset"), "Texture2D:\n  m_LightmapFormat: 0\n");
    assertEquals(await patchProjectSettingsForRgbmLightmaps(temp, false), {
      rgbmDetected: false,
      patched: false,
    });
    assertEquals(await Deno.readTextFile(settingsPath), baseSettingsLf);

    // Add an RGBM lightmap (.texture2D) -> dryRun reports patch without modifying file
    await Deno.writeTextFile(
      join(assetsDir, "Lightmap-0_comp_light.texture2D"),
      "Texture2D:\n  m_LightmapFormat: 2\n  _typelessdata: deadbeef\n",
    );
    assertEquals(await patchProjectSettingsForRgbmLightmaps(temp, true), {
      rgbmDetected: true,
      patched: true,
    });
    assertEquals(await Deno.readTextFile(settingsPath), baseSettingsLf);

    // Apply patch (LF)
    assertEquals(await patchProjectSettingsForRgbmLightmaps(temp, false), {
      rgbmDetected: true,
      patched: true,
    });
    const expectedLf = [
      "PlayerSettings:",
      "  mobileMTRendering: {}",
      "  m_BuildTargetGroupLightmapEncodingQuality:",
      "  - m_BuildTarget: Standalone",
      "    m_EncodingQuality: 1",
      "  m_BuildTargetGroupLightmapSettings: []",
      "",
    ].join("\n");
    assertEquals(await Deno.readTextFile(settingsPath), expectedLf);

    // Second run is idempotent
    assertEquals(await patchProjectSettingsForRgbmLightmaps(temp, false), {
      rgbmDetected: true,
      patched: false,
    });
    assertEquals(await Deno.readTextFile(settingsPath), expectedLf);

    // CRLF preservation with .exr.meta RGBM lightmap
    await Deno.remove(join(assetsDir, "Lightmap-0_comp_light.texture2D"));
    await Deno.writeTextFile(join(assetsDir, "Lightmap-0.exr.meta"), "TextureImporter:\r\n  m_LightmapFormat: 2\r\n");
    const baseSettingsCrlf = baseSettingsLf.replaceAll("\n", "\r\n");
    await Deno.writeTextFile(settingsPath, baseSettingsCrlf);

    assertEquals(await patchProjectSettingsForRgbmLightmaps(temp, false), {
      rgbmDetected: true,
      patched: true,
    });
    assertEquals(await Deno.readTextFile(settingsPath), expectedLf.replaceAll("\n", "\r\n"));
  } finally {
    await Deno.remove(temp, { recursive: true });
  }
});

Deno.test("fixOggMetaQuality updates exact quality: 0 lines to 0.75 while preserving non-zero values and EOL", async () => {
  const temp = await Deno.makeTempDir({ prefix: "sfm-bootstrap-ogg-" });
  try {
    const audioDir = join(temp, "Assets", "Audio");
    await ensureDir(audioDir);

    const zeroOggLf = join(audioDir, "Music.ogg.meta");
    const zeroOggCrlf = join(audioDir, "Sfx.ogg.meta");
    const customOgg = join(audioDir, "Voice.ogg.meta");
    const nonAudioOgg = join(audioDir, "Data.ogg.meta");

    const zeroLfContent = [
      "fileFormatVersion: 2",
      "AudioImporter:",
      "  defaultSettings:",
      "    compressionFormat: 1",
      "    quality: 0",
      "  output:",
      "    outputSettings:",
      "      quality: 0",
      "",
    ].join("\n");
    const zeroCrlfContent = [
      "fileFormatVersion: 2",
      "AudioImporter:",
      "  defaultSettings:",
      "    quality: 0",
      "",
    ].join("\r\n");
    const customContent = [
      "fileFormatVersion: 2",
      "AudioImporter:",
      "  defaultSettings:",
      "    quality: 0.5",
      "  output:",
      "    outputSettings:",
      "      quality: 0.75",
      "",
    ].join("\n");
    const nonAudioContent = "fileFormatVersion: 2\nDefaultImporter:\n  quality: 0\n";

    await Deno.writeTextFile(zeroOggLf, zeroLfContent);
    await Deno.writeTextFile(zeroOggCrlf, zeroCrlfContent);
    await Deno.writeTextFile(customOgg, customContent);
    await Deno.writeTextFile(nonAudioOgg, nonAudioContent);

    // Dry run counts without writing
    assertEquals(await fixOggMetaQuality(temp, true), 2);
    assertEquals(await Deno.readTextFile(zeroOggLf), zeroLfContent);

    // Apply fix
    assertEquals(await fixOggMetaQuality(temp, false), 2);
    assertEquals(await Deno.readTextFile(zeroOggLf), zeroLfContent.replaceAll("quality: 0", "quality: 0.75"));
    assertEquals(await Deno.readTextFile(zeroOggCrlf), zeroCrlfContent.replaceAll("quality: 0", "quality: 0.75"));
    assertEquals(await Deno.readTextFile(customOgg), customContent);
    assertEquals(await Deno.readTextFile(nonAudioOgg), nonAudioContent);

    // Second run is a no-op
    assertEquals(await fixOggMetaQuality(temp, false), 0);
  } finally {
    await Deno.remove(temp, { recursive: true });
  }
});

Deno.test("ensureSpritePackageInManifest auto-adds com.unity.2d.sprite when sprites exist", async () => {
  const temp = await Deno.makeTempDir({ prefix: "sfm-bootstrap-sprite-" });
  try {
    const texDir = join(temp, "Assets", "Textures");
    const editorDir = join(temp, "Assets", "Editor");
    const pkgDir = join(temp, "Packages");
    const manifestPath = join(pkgDir, "manifest.json");
    await ensureDir(texDir);
    await ensureDir(editorDir);
    await ensureDir(pkgDir);

    const initialManifest = {
      dependencies: {
        "com.unity.addressables": "1.19.4",
        "com.unity.modules.ui": "1.0.0",
      },
    };
    await Deno.writeTextFile(manifestPath, JSON.stringify(initialManifest, null, 2) + "\n");

    // Non-sprite texture and Editor-only sprite -> no-op
    await Deno.writeTextFile(join(texDir, "Albedo.png.meta"), "TextureImporter:\n  textureType: 0\n");
    await Deno.writeTextFile(join(editorDir, "Gizmo.png.meta"), "TextureImporter:\n  textureType: 8\n");
    assertEquals(await ensureSpritePackageInManifest(temp, false), {
      spritesDetected: false,
      added: false,
    });
    assertEquals(JSON.parse(await Deno.readTextFile(manifestPath)), initialManifest);

    // Add a real Sprite asset -> dryRun reports addition without modifying manifest
    await Deno.writeTextFile(join(texDir, "HudIcon.png.meta"), "TextureImporter:\n  textureType: 8\n");
    assertEquals(await ensureSpritePackageInManifest(temp, true), {
      spritesDetected: true,
      added: true,
    });
    assertEquals(JSON.parse(await Deno.readTextFile(manifestPath)), initialManifest);

    // Apply addition -> inserted in sorted order without clobbering existing packages
    assertEquals(await ensureSpritePackageInManifest(temp, false), {
      spritesDetected: true,
      added: true,
    });
    const updated = JSON.parse(await Deno.readTextFile(manifestPath));
    assertEquals(Object.keys(updated.dependencies), [
      "com.unity.2d.sprite",
      "com.unity.addressables",
      "com.unity.modules.ui",
    ]);
    assertEquals(updated.dependencies["com.unity.2d.sprite"], "1.0.0");

    // Second run is a no-op
    assertEquals(await ensureSpritePackageInManifest(temp, false), {
      spritesDetected: true,
      added: false,
    });

    // Existing custom version is never overwritten
    const pinnedManifest = {
      dependencies: {
        "com.unity.2d.sprite": "1.0.1",
        "com.unity.modules.ui": "1.0.0",
      },
    };
    await Deno.writeTextFile(manifestPath, JSON.stringify(pinnedManifest, null, 2) + "\n");
    assertEquals(await ensureSpritePackageInManifest(temp, false), {
      spritesDetected: true,
      added: false,
    });
    assertEquals(JSON.parse(await Deno.readTextFile(manifestPath)), pinnedManifest);
  } finally {
    await Deno.remove(temp, { recursive: true });
  }
});
