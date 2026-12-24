import { assert, assertEquals, assertMatch, assertRejects } from "@std/assert";
import { join } from "@std/path";
import { loadConfig } from "../config.ts";

Deno.test("loadConfig rejects escaping candidate directories and resolves IL2CPP/Mono datasets", async () => {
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

    const config = await loadConfig([], [
      ["game.scriptingBackend", "il2cpp"],
      ["datasets.gameAssembly", "original/files/GameAssembly.dll"],
      ["datasets.decompiledRoot", "extracted/decompiled-cs/output/cs-code"],
      ["datasets.il2cppDatabase", "extracted/il2cpp-metadata/output/il2cpp.sqlite"],
      ["mcpReconstruct.workspaceRoot", workspace],
      ["mcpReconstruct.workRoot", join(root, "work")],
      ["mcpReconstruct.tasks", [{ fullType: "Example.Candidate", directory: "task" }]],
      ["mcpReconstruct.tasks[0].fullType", "Example.Other"],
    ]);
    assertEquals(config.scriptingBackend, "il2cpp");
    assertEquals(config.workspaceRoot, workspace);
    assertEquals(config.workRoot, join(root, "work"));
    assertEquals(config.tasks[0].fullType, "Example.Other");
    assertEquals(config.tasks[0].sourcePath, join(taskDir, "Candidate.cs"));
    assert(config.layout.sourceRoot.endsWith("/extracted/decompiled-cs/output/cs-code/Assembly-CSharp"));
    assert(config.layout.kuna !== null);
    assert(config.layout.kuna.binary.endsWith("/vendor/kuna/install/kuna"));
    assert(config.layout.kuna.il2cppDir.endsWith("/extracted/il2cpp-metadata/output"));
    assertEquals(config.layout.kuna.ssa, true);
    assertEquals(config.layout.kuna.lang, "c");

    // Mono backend does not require IL2CPP datasets and derives managedDir + sourceRoot cleanly.
    const monoConfig = await loadConfig([], [
      ["game.scriptingBackend", "mono"],
      ["datasets.il2cppDatabase", null],
      ["datasets.decompiledRoot", "extracted/decompiled-cs/output/cs-code"],
      ["datasets.managedDir", "original/files/Demo_Data/Managed"],
      ["mcpReconstruct.assembly", "Example.Plugin"],
      ["mcpReconstruct.workspaceRoot", workspace],
      ["mcpReconstruct.tasks", [{ fullType: "Example.Candidate", directory: "task" }]],
    ]);
    assertEquals(monoConfig.scriptingBackend, "mono");
    assertEquals(monoConfig.layout.kuna, null);
    assert(monoConfig.layout.sourceRoot.endsWith("/extracted/decompiled-cs/output/cs-code/Example.Plugin"));
    assert(monoConfig.layout.managedDir?.endsWith("/original/files/Demo_Data/Managed"));

    // Derives sourceRoot from datasets.decompiledRoot + assembly and honors kuna.* overrides.
    const defaultDerived = await loadConfig([], [
      ["game.scriptingBackend", "il2cpp"],
      ["datasets.gameAssembly", "original/files/GameAssembly.dll"],
      ["datasets.decompiledRoot", "extracted/decompiled-cs/output/cs-code"],
      ["datasets.il2cppDatabase", "extracted/il2cpp-metadata/output/il2cpp.sqlite"],
      ["kuna.binary", join(root, "custom-kuna")],
      ["kuna.il2cppDir", join(root, "custom-meta")],
      ["kuna.ssa", false],
      ["kuna.lang", "csharp"],
      ["mcpReconstruct.assembly", "Example.Plugin"],
      ["mcpReconstruct.workspaceRoot", workspace],
      ["mcpReconstruct.tasks", [{ fullType: "Example.Candidate", directory: "task" }]],
    ]);
    assert(defaultDerived.layout.sourceRoot.endsWith("/extracted/decompiled-cs/output/cs-code/Example.Plugin"));
    assertEquals(defaultDerived.layout.kuna, {
      binary: join(root, "custom-kuna"),
      il2cppDir: join(root, "custom-meta"),
      ssa: false,
      lang: "csharp",
    });

    await assertRejects(
      () =>
        loadConfig([], [
          ["mcpReconstruct.workspaceRoot", workspace],
          ["mcpReconstruct.tasks", [{ fullType: "Example.Candidate", directory: "../outside" }]],
        ]),
      Error,
      "real subdirectory",
    );

    await assertRejects(
      () =>
        loadConfig([], [
          ["mcpReconstruct.workspaceRoot", workspace],
          ["mcpReconstruct.tasks", [{ fullType: "Example.Candidate", directory: "linked" }]],
        ]),
      Error,
      "real subdirectory",
    );

    const symlinkFileTask = join(workspace, "symlink-file-task");
    await Deno.mkdir(symlinkFileTask);
    await Deno.symlink(join(outsideDir, "Candidate.cs"), join(symlinkFileTask, "Candidate.cs"));
    await assertRejects(
      () =>
        loadConfig([], [
          ["mcpReconstruct.workspaceRoot", workspace],
          ["mcpReconstruct.tasks", [{ fullType: "Example.Candidate", directory: "symlink-file-task" }]],
        ]),
      Error,
    );

    await assertRejects(() => loadConfig(), Error, "workspaceRoot and mcpReconstruct.tasks");
    assertMatch(config.tasks[0].sourcePath, /Candidate\.cs$/);
  } finally {
    await Deno.remove(root, { recursive: true });
  }
});
