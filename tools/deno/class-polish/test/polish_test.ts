import { assert, assertEquals, assertRejects, assertStringIncludes } from "@std/assert";
import { runWithSlots, Semaphore } from "../../lib/concurrency.ts";
import { loadAgentFiles, type ProvidersMap } from "../../lib/opencode.ts";
import { buildPolishServerConfig } from "../agent.ts";
import { loadConfig } from "../config.ts";
import { classifyPolishTask, formatIncomingNeighborList, formatSymbolTable, renderPolishPrompt } from "../polish.ts";
import type { InspectResult } from "../sfm_polish.ts";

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

Deno.test("loadConfig validates all vs files, verifyConcurrency, derived project/dll, and rejects escaping paths", async () => {
  const withAll = await loadConfig([], [["classPolish.all", true], ["classPolish.verifyConcurrency", 6]]);
  assertEquals(withAll.all, true);
  assertEquals(withAll.files, []);
  assertEquals(withAll.verifyConcurrency, 6);
  assert(withAll.sfmToolsDll.endsWith("/Sfm.Tools.dll"));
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
    "relative .cs path",
  );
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

Deno.test("classifyPolishTask rejects timed-out or crashed workers even when empty plan verifies", () => {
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
    neighbors: [
      { fullType: "Sfm.ReconstructionAttribute", relativePath: "SfmReconstructionAttribute.cs", absolutePath: "/x" },
    ],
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
