import { assert, assertEquals, assertThrows } from "@std/assert";
import { join } from "@std/path";
import { loadAgentFiles, type ProvidersMap } from "../../lib/opencode/config.ts";
import { buildReconstructServerConfig, reconstructSlotAgentName } from "../agent.ts";
import { resolveStaleOverridePath } from "../batch.ts";
import { defaultAgentDir, defaultStepBudget, loadConfig, resolveTaskSteps, stepBudgetSchema } from "../config.ts";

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
  assertEquals(resolveTaskSteps(1024, null, defaultStepBudget), 20);
  assertEquals(resolveTaskSteps(8 * 1024, null, defaultStepBudget), 25);
  assertEquals(resolveTaskSteps(15 * 1024, null, defaultStepBudget), 30);
  assertEquals(resolveTaskSteps(30 * 1024, null, defaultStepBudget), 42);
  assertEquals(resolveTaskSteps(120 * 1024, null, defaultStepBudget), 60);

  // Explicit fixed steps override dynamic budget
  assertEquals(resolveTaskSteps(1024, 45, defaultStepBudget), 45);
  assertEquals(resolveTaskSteps(120 * 1024, 15, defaultStepBudget), 15);

  // Invalid budget bounds are rejected
  assertThrows(() => stepBudgetSchema.parse({ base: 18, perKb: 0.8, min: 40, max: 20 }));
});

Deno.test("Mono config allows null idaUrl and selects the Mono reconstruction agent prompt by default", async () => {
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
        "mcp:",
        "  idaPro:",
        "    url: null",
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
    assertEquals(cfg.idaUrl, null);
    assertEquals(cfg.layout.managedDir, join(cfg.layout.repoRoot, "original", "files", "Demo_Data", "Managed"));
    assert(cfg.agentDir.endsWith("/agents/reconstruct-mono"));
    assert(defaultAgentDir("/repo", "il2cpp").endsWith("/agents/reconstruct-il2cpp"));
    assert(defaultAgentDir("/repo", "mono").endsWith("/agents/reconstruct-mono"));

    const monoAgent = await loadAgentFiles(cfg.agentDir);
    assertEquals(monoAgent.agent.name, "reconstruct-mono");
    assert(monoAgent.agent.system.includes("Unity {{unityVersion}} Mono"));

    assertEquals(cfg.workRoot, join(cfg.layout.repoRoot, "tools", "deno", "mcp-reconstruct"));
    const customWorkRoot = join(directory, "ida-work");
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
