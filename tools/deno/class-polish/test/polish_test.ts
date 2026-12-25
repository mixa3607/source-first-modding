import { assert, assertEquals, assertRejects, assertStringIncludes } from "@std/assert";
import { loadAgentFiles, type ProvidersMap } from "../../lib/opencode/config.ts";
import { filterByPrefixes, matchesPathPrefix, normalizePathPrefix } from "../../lib/prefix_filter.ts";
import {
  buildPolishServerConfig,
  formatIncomingNeighborList,
  formatSymbolTable,
  renderPolishPrompt,
} from "../agent.ts";
import { loadConfig } from "../config.ts";
import type { InspectResult } from "../sfm_polish.ts";
import { classifyPolishTask } from "../summary.ts";

const testProviders: ProvidersMap = {
  "opencode-go": {
    name: "OpenCode Go",
    env: ["OPENCODE_API_KEY"],
    package: "@opencode/ai/providers/openai-compatible",
    settings: {
      baseURL: "https://opencode.ai/inference/go/openai/v1",
      apiKey: "{env:OPENCODE_API_KEY}",
    },
    models: {
      "deepseek-v4.1-flash": {
        capabilities: {
          reasoning: {
            supported: true,
            effort: ["low", "high", "max"],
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

Deno.test("loadConfig validates all vs files, verifyConcurrency, derived project, and rejects escaping paths", async () => {
  const withAll = await loadConfig([], [["classPolish.all", true], ["classPolish.verifyConcurrency", 6]]);
  assertEquals(withAll.all, true);
  assertEquals(withAll.files, []);
  assertEquals(withAll.verifyConcurrency, 6);
  assert(withAll.project.endsWith("/extracted/reconstructed-cs/output/Assembly-CSharp/Assembly-CSharp.csproj"));
  assert(withAll.opencode.endsWith("/vendor/opencode/install/opencode"));

  const withAssembly = await loadConfig([], [
    ["classPolish.all", true],
    ["classPolish.assembly", "Example.Plugin"],
  ]);
  assert(
    withAssembly.project.endsWith(
      "/extracted/reconstructed-cs/output/Example.Plugin/Example.Plugin.csproj",
    ),
  );

  const withFile = await loadConfig([], [
    ["classPolish.files", ["Game/Scripts/Base/GameEvent.cs"]],
  ]);
  assertEquals(withFile.all, false);
  assertEquals(withFile.files, ["Game/Scripts/Base/GameEvent.cs"]);

  await assertRejects(
    () => loadConfig([], []),
    Error,
    "Set all=true or provide at least one relative .cs path",
  );
  await assertRejects(
    () =>
      loadConfig([], [
        ["classPolish.all", true],
        ["classPolish.files", ["Game/Scripts/Base/GameEvent.cs"]],
      ]),
    Error,
    "Cannot combine all=true with an explicit files list",
  );
  await assertRejects(
    () => loadConfig([], [["classPolish.files", ["../outside.cs"]]]),
    Error,
    "relative path",
  );
  await assertRejects(
    () =>
      loadConfig([], [
        ["classPolish.files", ["Game/Scripts/Base/GameEvent.cs"]],
        ["classPolish.includePrefixes", ["Game/Scripts"]],
      ]),
    Error,
    "includePrefixes can only be used with all=true",
  );
  await assertRejects(
    () =>
      loadConfig([], [
        ["classPolish.files", ["Game/Scripts/Base/GameEvent.cs"]],
        ["classPolish.excludePrefixes", ["InControl/"]],
      ]),
    Error,
    "excludePrefixes can only be used with all=true",
  );
  await assertRejects(
    () =>
      loadConfig([], [
        ["classPolish.all", true],
        ["classPolish.includePrefixes", ["HumanAPI", "./HumanAPI/"]],
      ]),
    Error,
    "includePrefixes must be unique",
  );
  await assertRejects(
    () =>
      loadConfig([], [
        ["classPolish.all", true],
        ["classPolish.excludePrefixes", ["InControl/", "InControl"]],
      ]),
    Error,
    "excludePrefixes must be unique",
  );
  for (const invalid of ["", "   ", "/", "./", "../escape", "HumanAPI/../Other", "C:/Windows", "A//B", "A/./B"]) {
    await assertRejects(
      () =>
        loadConfig([], [
          ["classPolish.all", true],
          ["classPolish.includePrefixes", [invalid]],
        ]),
      Error,
      "relative path prefix",
    );
  }

  const withPrefixes = await loadConfig([], [
    ["classPolish.all", true],
    ["classPolish.includePrefixes", ["./HumanAPI/", "Scripts\\Game\\"]],
    ["classPolish.excludePrefixes", ["/HumanAPI/Generated/"]],
  ]);
  assertEquals(withPrefixes.includePrefixes, ["HumanAPI", "Scripts/Game"]);
  assertEquals(withPrefixes.excludePrefixes, ["HumanAPI/Generated"]);
});

Deno.test("filterPolishFiles applies segment-boundary include/exclude prefix filtering", () => {
  assertEquals(normalizePathPrefix("./HumanAPI/"), "HumanAPI");
  assertEquals(normalizePathPrefix("\\Scripts\\Game\\"), "Scripts/Game");

  assert(matchesPathPrefix("Foo/A.cs", "Foo"));
  assert(matchesPathPrefix("Foo/Sub/B.cs", "Foo/"));
  assert(matchesPathPrefix("Foo/A.cs", "Foo/A.cs"));
  assert(!matchesPathPrefix("FooBar/A.cs", "Foo"));
  assert(!matchesPathPrefix("FooBar/A.cs", "Foo/"));
  assert(!matchesPathPrefix("Foo/A.cs.bak", "Foo/A.cs"));

  const files = [
    "Foo/A.cs",
    "Foo/Generated/Gen.cs",
    "Foo/Sub/B.cs",
    "FooBar/A.cs",
    "InControl/Device.cs",
    "RootType.cs",
  ];

  const filterPolishFiles = (
    items: readonly string[],
    includePrefixes: readonly string[],
    excludePrefixes: readonly string[],
  ) => filterByPrefixes(items, includePrefixes, excludePrefixes, matchesPathPrefix, normalizePathPrefix);

  assertEquals(filterPolishFiles(files, [], []), files);
  assertEquals(filterPolishFiles(files, ["Foo/"], []), [
    "Foo/A.cs",
    "Foo/Generated/Gen.cs",
    "Foo/Sub/B.cs",
  ]);
  assertEquals(filterPolishFiles(files, [], ["InControl", "FooBar"]), [
    "Foo/A.cs",
    "Foo/Generated/Gen.cs",
    "Foo/Sub/B.cs",
    "RootType.cs",
  ]);
  assertEquals(filterPolishFiles(files, ["Foo"], ["Foo/Generated/"]), [
    "Foo/A.cs",
    "Foo/Sub/B.cs",
  ]);
  assertEquals(filterPolishFiles(files, ["Missing"], []), []);
});

Deno.test("buildPolishServerConfig isolates each slot agent to its own plan file and MCP server", async () => {
  const agentDir = new URL("../agents/polish", import.meta.url).pathname;
  const files = await loadAgentFiles(agentDir);
  const config = buildPolishServerConfig({
    agent: files.agent,
    game: testGame,
    assembly: "Assembly-CSharp",
    providers: testProviders,
    model: "opencode-go/deepseek-v4.1-flash#low",
    steps: 14,
    assemblyRoot: "/tmp/assembly-root",
    slots: [
      {
        index: 0,
        agentName: "polish-0",
        mcpServerName: "polish_0",
        verifyToolName: "polish_0_verify_plan",
        planRelPath: "slot-0/plan.json",
        planPath: "/tmp/polish-work/slot-0/plan.json",
        connection: { url: "http://127.0.0.1:12345/mcp", headers: { Authorization: "Bearer tok0" } },
      },
      {
        index: 1,
        agentName: "polish-1",
        mcpServerName: "polish_1",
        verifyToolName: "polish_1_verify_plan",
        planRelPath: "slot-1/plan.json",
        planPath: "/tmp/polish-work/slot-1/plan.json",
        connection: { url: "http://127.0.0.1:12345/mcp", headers: { Authorization: "Bearer tok1" } },
      },
    ],
  });

  const agents = config.agents as Record<string, { permissions: Array<Record<string, string>>; system: string }>;
  assertEquals(agents["polish-0"].permissions[0], { action: "*", resource: "*", effect: "deny" });
  assertEquals(
    agents["polish-0"].permissions.filter((p) => p.action === "edit"),
    [
      { action: "edit", resource: "slot-0/plan.json", effect: "allow" },
      { action: "edit", resource: "/tmp/polish-work/slot-0/plan.json", effect: "allow" },
    ],
  );
  assertEquals(
    agents["polish-1"].permissions.filter((p) => p.action.startsWith("polish_")),
    [{ action: "polish_1_*", resource: "*", effect: "allow" }],
  );
  assertStringIncludes(agents["polish-0"].system, "DemoGame v1.2.3 (Unity 2022.3.62f2, `Assembly-CSharp`)");
  assertStringIncludes(agents["polish-0"].system, "slot-0/plan.json");
  assertStringIncludes(agents["polish-0"].system, "polish_0_verify_plan");
  assertStringIncludes(agents["polish-1"].system, "slot-1/plan.json");
  assertStringIncludes(agents["polish-1"].system, "polish_1_verify_plan");
});

Deno.test("classifyPolishTask rejects timed-out, crashed, and fatal-provider workers", () => {
  assertEquals(
    classifyPolishTask(
      { started: true, exitCode: 1, timedOut: false, aborted: false, error: "OpenCode exited with status 1" },
      { passed: true },
      undefined,
    ).status,
    "infra-failed",
  );
  assertEquals(
    classifyPolishTask(
      { started: true, exitCode: 143, timedOut: true, aborted: false, error: "OpenCode timed out" },
      { passed: true },
      undefined,
    ).status,
    "infra-failed",
  );
  assertEquals(
    classifyPolishTask(
      {
        started: true,
        exitCode: 143,
        timedOut: false,
        aborted: true,
        fatalProviderError: "Fatal provider.quota (HTTP 429): limit reached",
      },
      undefined,
      undefined,
    ),
    { status: "infra-failed", error: "Fatal provider.quota (HTTP 429): limit reached" },
  );
  assertEquals(
    classifyPolishTask(
      { started: true, exitCode: 143, timedOut: false, aborted: true, error: "OpenCode was stopped" },
      undefined,
      undefined,
    ).status,
    "infra-failed",
  );
  assertEquals(
    classifyPolishTask(
      { started: false, exitCode: null, timedOut: false, aborted: true, error: "OpenCode was stopped" },
      undefined,
      undefined,
    ).status,
    "not-run",
  );
  assertEquals(
    classifyPolishTask(
      { started: true, exitCode: 0, timedOut: false, aborted: false },
      { passed: true },
      undefined,
    ).status,
    "passed",
  );
});

Deno.test("renderPolishPrompt formats outgoing/incoming neighbors and slot plan/tool", async () => {
  const agentDir = new URL("../agents/polish", import.meta.url).pathname;
  const files = await loadAgentFiles(agentDir);
  const inspect: InspectResult = {
    targetFile: "/repo/Assembly-CSharp/Demo/GameEvent.cs",
    relativePath: "Demo/GameEvent.cs",
    types: ["Demo.GameEvent"],
    uninformativeCount: 0,
    symbols: [],
    commentTargets: [],
    neighbors: [],
    incomingNeighbors: [
      {
        fullType: "Demo.EventManager",
        relativePath: "Demo/EventManager.cs",
        absolutePath: "/repo/Assembly-CSharp/Demo/EventManager.cs",
        referenceCount: 17,
      },
    ],
  };

  assertStringIncludes(formatSymbolTable(inspect), "no uninformative locals/parameters");
  assertStringIncludes(formatIncomingNeighborList(inspect), "Demo.EventManager` (17 refs)");
  const rendered = renderPolishPrompt(files.prompt, "Demo/GameEvent.cs", inspect.targetFile, inspect, {
    planFile: "slot-3/plan.json",
    verifyTool: "polish_3_verify_plan",
  });
  assertStringIncludes(rendered, "slot-3/plan.json");
  assertStringIncludes(rendered, "polish_3_verify_plan()");
  assertStringIncludes(rendered, "## Incoming files referencing this type");
  assertStringIncludes(rendered, "Demo.EventManager` (17 refs)");
});
