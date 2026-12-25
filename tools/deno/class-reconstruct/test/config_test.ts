import { assert, assertEquals, assertRejects, assertThrows } from "@std/assert";
import { join } from "@std/path";
import { DatabaseSync } from "node:sqlite";
import { loadAgentFiles, type ProvidersMap } from "../../lib/opencode/config.ts";
import { filterByPrefixes, matchesTypePrefix, normalizeTypePrefix } from "../../lib/prefix_filter.ts";
import {
  discoverReconstructTypes,
  discoverTypesFromIl2CppDatabase,
  discoverTypesFromMonoDatabase,
} from "../../lib/reconstruct/discovery.ts";
import { buildReconstructServerConfig, reconstructSlotAgentName } from "../agent.ts";
import { defaultAgentDir, loadConfig, resolveTaskSteps, stepBudgetSchema } from "../config.ts";
import { resolveStaleOverridePath } from "../task.ts";

const toolDirectory = join(import.meta.dirname!, "..");
const agentDirectory = join(toolDirectory, "agents/reconstruct-il2cpp");
const model = "nous/deepseek/deepseek-v4.1-flash-1017#high";

const testProviders: ProvidersMap = {
  nous: {
    name: "Nous Research",
    env: ["NOUS_API_KEY"],
    package: "@opencode/ai/providers/openai-compatible",
    settings: {
      baseURL: "https://inference-api.nousresearch.com/v1",
      apiKey: "{env:NOUS_API_KEY}",
    },
    models: {
      "deepseek/deepseek-v4.1-flash-1017": {
        capabilities: {
          reasoning: {
            supported: true,
            effort: ["low", "medium", "high"],
          },
        },
      },
    },
  },
};

const testGame = {
  name: "DemoGame",
  version: "1.2.3",
  unityVersion: "2022.3.62f2",
  scriptingBackend: "il2cpp" as const,
};

Deno.test("server config isolates per-slot permissions, MCP tokens, dynamic step budgets, and selected provider only", async () => {
  const agent = await loadAgentFiles(agentDirectory);
  assertEquals(agent.agent.name, "reconstruct-il2cpp");
  const token0 = "worker-token-slot0-123456";
  const token1 = "worker-token-slot1-654321";
  const serverConfig = buildReconstructServerConfig({
    agent: { ...agent.agent, name: "test-agent" },
    game: testGame,
    assembly: "Assembly-CSharp",
    providers: testProviders,
    model,
    stepBudgets: [12, 24],
    referenceRoot: "/tmp/example/reference",
    slots: [
      {
        index: 0,
        mcpServerName: "reconstruct_0",
        candidateRelPath: "slot-0/Candidate.cs",
        candidatePath: "/tmp/example/work/slot-0/Candidate.cs",
        connection: {
          url: "http://127.0.0.1:4321/mcp",
          headers: { Authorization: `Bearer ${token0}` },
        },
      },
      {
        index: 1,
        mcpServerName: "reconstruct_1",
        candidateRelPath: "slot-1/Candidate.cs",
        candidatePath: "/tmp/example/work/slot-1/Candidate.cs",
        connection: {
          url: "http://127.0.0.1:4321/mcp",
          headers: { Authorization: `Bearer ${token1}` },
        },
      },
    ],
  });

  const providers = serverConfig.providers as Record<string, unknown>;
  assertEquals(Object.keys(providers), ["nous"]);

  const mcp = serverConfig.mcp as { servers: Record<string, Record<string, unknown>> };
  assertEquals(Object.keys(mcp.servers), ["reconstruct_0", "reconstruct_1"]);
  const server0 = mcp.servers.reconstruct_0;
  assertEquals(server0.type, "remote");
  assertEquals(server0.url, "http://127.0.0.1:4321/mcp");
  assertEquals(server0.oauth, false);
  assertEquals(server0.codemode, false);
  assertEquals((server0.headers as Record<string, string>).Authorization, `Bearer ${token0}`);

  const agents = serverConfig.agents as Record<string, { steps: number; system: string; permissions: unknown[] }>;
  assertEquals(Object.keys(agents), [
    reconstructSlotAgentName("test-agent", 0, 12, false),
    reconstructSlotAgentName("test-agent", 0, 24, false),
    reconstructSlotAgentName("test-agent", 1, 12, false),
    reconstructSlotAgentName("test-agent", 1, 24, false),
  ]);
  const configuredAgent = agents["test-agent-0-s12"];
  assertEquals(configuredAgent.steps, 12);
  assert(configuredAgent.system.includes("up to 12 model steps"));
  assert(configuredAgent.system.includes("`slot-0/Candidate.cs`"));
  assert(configuredAgent.system.includes("`reconstruct_0_get_task_context`"));
  assert(
    configuredAgent.system.replaceAll(/\s+/g, " ").includes(
      "DemoGame v1.2.3 (Unity 2022.3.62f2 IL2CPP, `Assembly-CSharp`)",
    ),
  );
  const permissions = configuredAgent.permissions as { action: string; resource: string; effect: string }[];
  assertEquals(permissions[0].action, "*");
  assertEquals(permissions[0].effect, "deny");
  assert(permissions.some((p) => p.action === "edit" && p.resource === "slot-0/Candidate.cs" && p.effect === "allow"));
  assert(!permissions.some((p) => p.resource.includes("slot-1")));
  assert(permissions.some((p) => p.action === "reconstruct_0_*" && p.effect === "allow"));
  assert(!permissions.some((p) => p.action === "reconstruct_1_*"));
  for (const action of ["shell", "glob", "grep", "webfetch", "websearch", "skill"]) {
    assert(!permissions.some((permission) => permission.action === action && permission.effect === "allow"));
  }
});

Deno.test("CLI supports --config and --set for both whole-array and indexed type overrides", async () => {
  const directory = await Deno.makeTempDir({ prefix: "class-reconstruct-cli-" });
  try {
    const profile = join(directory, "profile.yaml");
    const missingOpenCode = join(directory, "missing-opencode");
    await Deno.writeTextFile(
      profile,
      [
        "opencode:",
        "  env:",
        "    NOUS_API_KEY: test-key-123456",
        "  providers:",
        "    nous:",
        "      env: [NOUS_API_KEY]",
        '      package: "@opencode/ai/providers/openai-compatible"',
        "      settings:",
        "        baseURL: https://inference-api.nousresearch.com/v1",
        '        apiKey: "{env:NOUS_API_KEY}"',
        "      models:",
        "        deepseek/deepseek-v4.1-flash-1017:",
        "          capabilities:",
        "            reasoning:",
        "              supported: true",
        "              effort: [low, medium, high]",
        "classReconstruct:",
        `  model: ${model}`,
        "  types: [Example.Type, Example.Type]",
        "",
      ].join("\n"),
    );

    const cases = [
      [[], "types must be unique"],
      [["--set", "classReconstruct.types[0]=Example.Type"], "types must be unique"],
      [["Example.Other"], "Unexpected argument: Example.Other"],
      [["--set", "classReconstruct.types=[Example.Other]"], missingOpenCode],
      [
        ["--set", "classReconstruct.types[0]=Example.First", "--set", "classReconstruct.types[1]=Example.Second"],
        missingOpenCode,
      ],
    ] as const;
    for (const [args, expected] of cases) {
      const result = await new Deno.Command(Deno.execPath(), {
        cwd: toolDirectory,
        args: [
          "run",
          "--allow-read",
          "--allow-env",
          "--allow-run",
          "cli.ts",
          "--config",
          profile,
          "--set",
          `opencode.binary=${missingOpenCode}`,
          ...args,
        ],
      }).output();
      const stderr = new TextDecoder().decode(result.stderr);
      assertEquals(result.code, 2, stderr);
      assert(stderr.includes(expected), stderr);
    }
  } finally {
    await Deno.remove(directory, { recursive: true });
  }
});

Deno.test("resolveTaskSteps scales with source size, clamps to [min, max], and respects fixed overrides", () => {
  const budget = { base: 18, perKb: 0.8, min: 20, max: 60 };
  assertEquals(resolveTaskSteps(1024, null, budget), 20);
  assertEquals(resolveTaskSteps(8 * 1024, null, budget), 25);
  assertEquals(resolveTaskSteps(15 * 1024, null, budget), 30);
  assertEquals(resolveTaskSteps(30 * 1024, null, budget), 42);
  assertEquals(resolveTaskSteps(120 * 1024, null, budget), 60);

  // Explicit fixed steps override dynamic budget
  assertEquals(resolveTaskSteps(1024, 45, budget), 45);
  assertEquals(resolveTaskSteps(120 * 1024, 15, budget), 15);

  // Invalid budget bounds are rejected
  assertThrows(() => stepBudgetSchema.parse({ base: 18, perKb: 0.8, min: 40, max: 20 }));
});

Deno.test("Mono config selects the Mono reconstruction agent prompt by default", async () => {
  const directory = await Deno.makeTempDir({ prefix: "class-reconstruct-mono-" });
  try {
    const profile = join(directory, "mono.yaml");
    await Deno.writeTextFile(
      profile,
      [
        "game:",
        "  scriptingBackend: mono",
        "datasets:",
        "  managedDir: original/files/Demo_Data/Managed",
        "opencode:",
        "  env:",
        "    NOUS_API_KEY: test-key-123456",
        "  providers:",
        "    nous:",
        "      env: [NOUS_API_KEY]",
        '      package: "@opencode/ai/providers/openai-compatible"',
        "      settings:",
        "        baseURL: https://inference-api.nousresearch.com/v1",
        '        apiKey: "{env:NOUS_API_KEY}"',
        "      models:",
        "        deepseek/deepseek-v4.1-flash-1017:",
        "          capabilities:",
        "            reasoning:",
        "              supported: true",
        "              effort: [low, medium, high]",
        "classReconstruct:",
        `  model: ${model}`,
        "  types: [Example.MonoType]",
        "",
      ].join("\n"),
    );

    const cfg = await loadConfig([profile]);
    assertEquals(cfg.game.scriptingBackend, "mono");
    assertEquals(cfg.layout.managedDir, join(cfg.layout.repoRoot, "original", "files", "Demo_Data", "Managed"));
    assert(cfg.agentDir.endsWith("/agents/reconstruct-mono"));
    assert(defaultAgentDir("/repo", "il2cpp").endsWith("/agents/reconstruct-il2cpp"));
    assert(defaultAgentDir("/repo", "mono").endsWith("/agents/reconstruct-mono"));

    const monoAgent = await loadAgentFiles(cfg.agentDir);
    assertEquals(monoAgent.agent.name, "reconstruct-mono");
    assert(monoAgent.agent.system.includes("Unity {{unityVersion}} Mono"));

    assertEquals(cfg.workRoot, join(cfg.layout.repoRoot, "tools", "deno", "mcp-reconstruct"));
    const customWorkRoot = join(directory, "reconstruct-work");
    const overridden = await loadConfig([profile], [["mcpReconstruct.workRoot", customWorkRoot]]);
    assertEquals(overridden.workRoot, customWorkRoot);
  } finally {
    await Deno.remove(directory, { recursive: true });
  }
});

Deno.test("resolveStaleOverridePath maps sourcePath relative to sourceRoot under extracted/reconstructed-cs/stale", () => {
  const stalePath = resolveStaleOverridePath(
    "/repo",
    "/repo/extracted/decompiled-cs/output/cs-code/Assembly-CSharp",
    "Assembly-CSharp",
    "/repo/extracted/decompiled-cs/output/cs-code/Assembly-CSharp/Game/Foo/Bar.cs",
  );
  assertEquals(stalePath, "/repo/extracted/reconstructed-cs/stale/Assembly-CSharp/Game/Foo/Bar.cs");
});

Deno.test("loadConfig validates all vs types and namespace/type prefix filters", async () => {
  const directory = await Deno.makeTempDir({ prefix: "class-reconstruct-prefixes-" });
  try {
    const profile = join(directory, "mono-base.yaml");
    await Deno.writeTextFile(
      profile,
      [
        "game:",
        "  scriptingBackend: mono",
        "datasets:",
        "  managedDir: original/files/Demo_Data/Managed",
        "opencode:",
        "  env:",
        "    NOUS_API_KEY: test-key-123456",
        "  providers:",
        "    nous:",
        "      env: [NOUS_API_KEY]",
        '      package: "@opencode/ai/providers/openai-compatible"',
        "      settings:",
        "        baseURL: https://inference-api.nousresearch.com/v1",
        '        apiKey: "{env:NOUS_API_KEY}"',
        "      models:",
        "        deepseek/deepseek-v4.1-flash-1017:",
        "          capabilities:",
        "            reasoning:",
        "              supported: true",
        "              effort: [low, medium, high]",
        "classReconstruct:",
        `  model: ${model}`,
        "",
      ].join("\n"),
    );

    const allWithPrefixes = await loadConfig([profile], [
      ["classReconstruct.all", true],
      ["classReconstruct.includePrefixes", ["HumanAPI.", "HFF.VR"]],
      ["classReconstruct.excludePrefixes", ["HumanAPI.Generated."]],
    ]);
    assertEquals(allWithPrefixes.all, true);
    assertEquals(allWithPrefixes.types, []);
    assertEquals(allWithPrefixes.includePrefixes, ["HumanAPI", "HFF.VR"]);
    assertEquals(allWithPrefixes.excludePrefixes, ["HumanAPI.Generated"]);

    const typesWithExclude = await loadConfig([profile], [
      ["classReconstruct.types", ["HumanAPI.PowerOutlet", "InControl.InputDevice"]],
      ["classReconstruct.excludePrefixes", ["InControl."]],
    ]);
    assertEquals(typesWithExclude.all, false);
    assertEquals(typesWithExclude.excludePrefixes, ["InControl"]);

    await assertRejects(
      () => loadConfig([profile], []),
      Error,
      "Set all=true or provide at least one fully-qualified type in types",
    );
    await assertRejects(
      () =>
        loadConfig([profile], [
          ["classReconstruct.all", true],
          ["classReconstruct.types", ["HumanAPI.PowerOutlet"]],
        ]),
      Error,
      "Cannot combine all=true with an explicit types list",
    );
    await assertRejects(
      () =>
        loadConfig([profile], [
          ["classReconstruct.all", true],
          ["classReconstruct.includePrefixes", ["HumanAPI", "HumanAPI."]],
        ]),
      Error,
      "includePrefixes must be unique",
    );
    await assertRejects(
      () =>
        loadConfig([profile], [
          ["classReconstruct.all", true],
          ["classReconstruct.excludePrefixes", ["InControl.", "InControl"]],
        ]),
      Error,
      "excludePrefixes must be unique",
    );
    for (const invalid of ["", "   ", ".", ".HumanAPI", "HumanAPI..Sub", "HumanAPI/Sub", "../Escape", "123Invalid"]) {
      await assertRejects(
        () =>
          loadConfig([profile], [
            ["classReconstruct.all", true],
            ["classReconstruct.includePrefixes", [invalid]],
          ]),
        Error,
        "namespace or type prefix",
      );
    }
  } finally {
    await Deno.remove(directory, { recursive: true });
  }
});

Deno.test("filterReconstructTypes and matchesTypePrefix handle namespace and generic boundaries", () => {
  assertEquals(normalizeTypePrefix("HumanAPI."), "HumanAPI");
  assert(matchesTypePrefix("HumanAPI.PowerOutlet", "HumanAPI"));
  assert(matchesTypePrefix("HumanAPI.LightLevel.Sun", "HumanAPI."));
  assert(matchesTypePrefix("HumanAPI.PowerOutlet", "HumanAPI.PowerOutlet"));
  assert(matchesTypePrefix("WorkshopTypeRepository<T>", "WorkshopTypeRepository"));
  assert(matchesTypePrefix("ES3Internal.ES3SerializableDictionary<TKey, TVal>", "ES3Internal"));
  assert(!matchesTypePrefix("HumanAPIV2.PowerOutlet", "HumanAPI"));
  assert(!matchesTypePrefix("HumanAPI.PowerOutletBase", "HumanAPI.PowerOutlet"));

  const types = [
    "Achievement",
    "HumanAPI.Generated.Stub",
    "HumanAPI.PowerOutlet",
    "HumanAPIV2.Sensor",
    "InControl.InputDevice",
  ];
  const filterReconstructTypes = (
    items: readonly string[],
    includePrefixes: readonly string[],
    excludePrefixes: readonly string[],
  ) => filterByPrefixes(items, includePrefixes, excludePrefixes, matchesTypePrefix, normalizeTypePrefix);

  assertEquals(filterReconstructTypes(types, ["HumanAPI."], ["HumanAPI.Generated"]), [
    "HumanAPI.PowerOutlet",
  ]);
  assertEquals(filterReconstructTypes(types, [], ["InControl", "HumanAPIV2"]), [
    "Achievement",
    "HumanAPI.Generated.Stub",
    "HumanAPI.PowerOutlet",
  ]);
});

Deno.test("backend-aware discovery resolves generic arities and filters generated files, enums, interfaces, and methodless PODs", async () => {
  const tempDir = await Deno.makeTempDir({ prefix: "class-reconstruct-backend-discover-" });
  try {
    const sourceRoot = join(tempDir, "Assembly-CSharp");
    await Deno.mkdir(join(sourceRoot, "ES3Internal"), { recursive: true });
    await Deno.mkdir(join(sourceRoot, "Game"), { recursive: true });
    await Deno.mkdir(join(sourceRoot, "Properties"), { recursive: true });
    await Deno.mkdir(join(sourceRoot, "Cpp2ILInjected"), { recursive: true });

    await Deno.writeTextFile(
      join(sourceRoot, "WorkshopTypeRepository.cs"),
      "public class WorkshopTypeRepository<T> {}\n",
    );
    await Deno.writeTextFile(
      join(sourceRoot, "ES3Internal", "ES3SerializableDictionary.cs"),
      "namespace ES3Internal { public class ES3SerializableDictionary<TKey, TVal> {} }\n",
    );
    await Deno.writeTextFile(join(sourceRoot, "Game", "Player.cs"), "namespace Game { public class Player {} }\n");
    await Deno.writeTextFile(
      join(sourceRoot, "Game", "NestedHolder.cs"),
      "namespace Game { public class NestedHolder {} }\n",
    );
    await Deno.writeTextFile(join(sourceRoot, "Game", "MyEnum.cs"), "namespace Game { public enum MyEnum {} }\n");
    await Deno.writeTextFile(
      join(sourceRoot, "Game", "IMyService.cs"),
      "namespace Game { public interface IMyService {} }\n",
    );
    await Deno.writeTextFile(
      join(sourceRoot, "Game", "MyDelegate.cs"),
      "namespace Game { public delegate void MyDelegate(); }\n",
    );
    await Deno.writeTextFile(
      join(sourceRoot, "Game", "PlainPod.cs"),
      "namespace Game { public struct PlainPod { public int X; } }\n",
    );
    await Deno.writeTextFile(
      join(sourceRoot, "UnitySourceGeneratedAssemblyMonoScriptTypes_v1.cs"),
      "class UnitySourceGeneratedAssemblyMonoScriptTypes_v1 {}\n",
    );
    await Deno.writeTextFile(
      join(sourceRoot, "SfmReconstructionAttribute.cs"),
      "namespace Sfm { class ReconstructionAttribute {} }\n",
    );
    await Deno.writeTextFile(
      join(sourceRoot, "Cpp2ILInjected", "Cpp2ILHelpers.cs"),
      "namespace Cpp2ILInjected { class Cpp2ILHelpers {} }\n",
    );
    await Deno.writeTextFile(join(sourceRoot, "Properties", "AssemblyInfo.cs"), "// assembly info\n");

    // 1. IL2CPP database discovery
    const il2cppDbPath = join(tempDir, "il2cpp.sqlite");
    {
      using db = new DatabaseSync(il2cppDbPath);
      db.exec(`
        CREATE TABLE types (id INTEGER PRIMARY KEY, image TEXT, namespace TEXT, name TEXT, kind TEXT, enclosing_type_id INTEGER, declaration TEXT);
        CREATE TABLE methods (type_id INTEGER, va_hex TEXT, name TEXT, declaration TEXT);
        CREATE TABLE script_methods (id INTEGER PRIMARY KEY, va_hex TEXT, name TEXT);

        INSERT INTO types VALUES (1, 'Assembly-CSharp.dll', 'Game', 'Player', 'class', NULL, 'public class Player');
        INSERT INTO methods VALUES (1, '0x180001000', 'Update', 'void Update()');

        -- Type whose only native method lives on a nested type
        INSERT INTO types VALUES (2, 'Assembly-CSharp.dll', 'Game', 'NestedHolder', 'class', NULL, 'public class NestedHolder');
        INSERT INTO types VALUES (3, 'Assembly-CSharp.dll', 'Game', 'NestedHolder.Inner', 'class', 2, 'public class Inner');
        INSERT INTO methods VALUES (3, '0x180002000', 'Run', 'void Run()');

        -- Open generic with methods only in script_methods instantiations
        INSERT INTO types VALUES (4, 'Assembly-CSharp.dll', 'ES3Internal', 'ES3SerializableDictionary<TKey, TVal>', 'class', NULL, 'public class ES3SerializableDictionary<TKey, TVal>');
        INSERT INTO methods VALUES (4, NULL, 'OnBeforeSerialize', 'void OnBeforeSerialize()');
        INSERT INTO script_methods VALUES (1, '0x180003000', 'ES3Internal.ES3SerializableDictionary<System.String, System.Int32>$$OnBeforeSerialize');

        -- Skipped kinds and methodless PODs
        INSERT INTO types VALUES (5, 'Assembly-CSharp.dll', 'Game', 'MyEnum', 'enum', NULL, 'public enum MyEnum');
        INSERT INTO types VALUES (6, 'Assembly-CSharp.dll', 'Game', 'IMyService', 'interface', NULL, 'public interface IMyService');
        INSERT INTO methods VALUES (6, '0x180004000', 'Execute', 'void Execute()');
        INSERT INTO types VALUES (7, 'Assembly-CSharp.dll', 'Game', 'MyDelegate', 'delegate', NULL, 'public delegate MyDelegate');
        INSERT INTO methods VALUES (7, '0x180005000', 'Invoke', 'void Invoke()');
        INSERT INTO types VALUES (8, 'Assembly-CSharp.dll', 'Game', 'PlainPod', 'struct', NULL, 'public struct PlainPod');

        -- Generated / compiler types / missing source / other assembly
        INSERT INTO types VALUES (9, 'Assembly-CSharp.dll', '', 'UnitySourceGeneratedAssemblyMonoScriptTypes_v1', 'class', NULL, 'internal class UnitySourceGeneratedAssemblyMonoScriptTypes_v1');
        INSERT INTO methods VALUES (9, '0x180006000', 'Get', 'void Get()');
        INSERT INTO types VALUES (10, 'Assembly-CSharp.dll', 'Cpp2ILInjected', 'Cpp2ILHelpers', 'class', NULL, 'internal class Cpp2ILHelpers');
        INSERT INTO methods VALUES (10, '0x180007000', 'Init', 'void Init()');
        INSERT INTO types VALUES (11, 'Assembly-CSharp.dll', '', '<PrivateImplementationDetails>', 'class', NULL, 'internal class <PrivateImplementationDetails>');
        INSERT INTO methods VALUES (11, '0x180008000', 'Compute', 'void Compute()');
        INSERT INTO types VALUES (12, 'Assembly-CSharp.dll', 'Game', 'MissingSource', 'class', NULL, 'public class MissingSource');
        INSERT INTO methods VALUES (12, '0x180009000', 'Run', 'void Run()');
        INSERT INTO types VALUES (13, 'Other.dll', 'Game', 'Player', 'class', NULL, 'public class Player');
        INSERT INTO methods VALUES (13, '0x18000A000', 'Update', 'void Update()');
      `);
    }

    assertEquals(await discoverTypesFromIl2CppDatabase(il2cppDbPath, "Assembly-CSharp", sourceRoot), [
      "ES3Internal.ES3SerializableDictionary<TKey, TVal>",
      "Game.NestedHolder",
      "Game.Player",
    ]);

    assertEquals(
      await discoverReconstructTypes({
        assembly: "Assembly-CSharp",
        layout: {
          repoRoot: tempDir,
          scriptingBackend: "il2cpp",
          gameAssembly: null,
          il2cppDatabase: il2cppDbPath,
          cpp2ilOutput: null,
          managedDir: null,
          unityDatabase: null,
          decompiledRoot: tempDir,
          sourceRoot,
          kuna: null,
        },
      }),
      [
        "ES3Internal.ES3SerializableDictionary<TKey, TVal>",
        "Game.NestedHolder",
        "Game.Player",
      ],
    );

    // 2. Mono metadata database discovery
    const monoDbPath = join(tempDir, "mono-index.sqlite");
    {
      using db = new DatabaseSync(monoDbPath);
      db.exec(`
        CREATE TABLE types (id INTEGER PRIMARY KEY, image TEXT, namespace TEXT, name TEXT, kind TEXT, enclosing_type_id INTEGER, declaration TEXT);
        CREATE TABLE methods (type_id INTEGER, token_hex TEXT, name TEXT, declaration TEXT);

        INSERT INTO types VALUES (1, 'Assembly-CSharp.dll', '', 'WorkshopTypeRepository<T>', 'class', NULL, 'public class WorkshopTypeRepository<T>');
        INSERT INTO methods VALUES (1, '0x06000001', 'AddItem', 'void AddItem(T item)');

        INSERT INTO types VALUES (2, 'Assembly-CSharp.dll', 'Game', 'Player', 'class', NULL, 'public class Player');
        INSERT INTO methods VALUES (2, '0x06000002', 'Update', 'void Update()');

        INSERT INTO types VALUES (3, 'Assembly-CSharp.dll', 'Game', 'MyEnum', 'enum', NULL, 'public enum MyEnum');
        INSERT INTO types VALUES (4, 'Assembly-CSharp.dll', 'Game', 'IMyService', 'interface', NULL, 'public interface IMyService');
        INSERT INTO methods VALUES (4, '0x06000003', 'Execute', 'void Execute()');
        INSERT INTO types VALUES (5, 'Assembly-CSharp.dll', 'Game', 'MyDelegate', 'delegate', NULL, 'public delegate MyDelegate');
        INSERT INTO methods VALUES (5, '0x06000004', 'Invoke', 'void Invoke()');
        INSERT INTO types VALUES (6, 'Assembly-CSharp.dll', 'Game', 'PlainPod', 'struct', NULL, 'public struct PlainPod');

        INSERT INTO types VALUES (7, 'Assembly-CSharp.dll', '', 'UnitySourceGeneratedAssemblyMonoScriptTypes_v1', 'class', NULL, 'internal class UnitySourceGeneratedAssemblyMonoScriptTypes_v1');
        INSERT INTO methods VALUES (7, '0x06000005', 'Get', 'void Get()');
        INSERT INTO types VALUES (8, 'Assembly-CSharp.dll', 'Sfm', 'ReconstructionAttribute', 'class', NULL, 'internal sealed class ReconstructionAttribute');
        INSERT INTO methods VALUES (8, '0x06000006', '.ctor', 'void .ctor()');
        INSERT INTO types VALUES (9, 'Assembly-CSharp.dll', '', '<PrivateImplementationDetails>', 'class', NULL, 'internal class <PrivateImplementationDetails>');
        INSERT INTO methods VALUES (9, '0x06000007', 'Compute', 'void Compute()');
      `);
    }

    assertEquals(await discoverTypesFromMonoDatabase(monoDbPath, "Assembly-CSharp", sourceRoot), [
      "Game.Player",
      "WorkshopTypeRepository<T>",
    ]);
  } finally {
    await Deno.remove(tempDir, { recursive: true });
  }
});
