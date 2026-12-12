import { assert, assertEquals, assertRejects } from "@std/assert";
import { join } from "@std/path";
import { buildWorkerEnvironment, parseWorkerEvents } from "../../lib/opencode.ts";

Deno.test("worker children receive a private allowlisted environment separated from workDir", async () => {
  const root = await Deno.makeTempDir({ prefix: "class-reconstruct-worker-" });
  const workDir = join(root, "work");
  const runtimeDir = join(root, "runtime");
  await Deno.mkdir(workDir);
  await Deno.mkdir(runtimeDir);
  try {
    const environment = await buildWorkerEnvironment({
      workDir,
      runtimeDir,
      config: { snapshots: false },
      credentials: { TEST_API_KEY: "credential-value-123456" },
      hostEnv: {
        PATH: "/usr/bin:/bin",
        OPENCODE_SESSION_ID: "must-not-leak",
        HTTPS_PROXY: "http://proxy.local:8080",
      },
    });
    assertEquals(environment.TEST_API_KEY, "credential-value-123456");
    assertEquals(environment.OPENCODE_CONFIG_CONTENT, '{"snapshots":false}');
    assertEquals(environment.OPENCODE_DISABLE_AUTOUPDATE, "1");
    assertEquals(environment.HTTPS_PROXY, "http://proxy.local:8080");
    assertEquals(environment.PWD, workDir);
    assert(environment.HOME.startsWith(runtimeDir));
    assert(environment.XDG_CONFIG_HOME.startsWith(runtimeDir));
    assert(!("OPENCODE_SESSION_ID" in environment));

    await assertRejects(
      () =>
        buildWorkerEnvironment({
          workDir,
          runtimeDir,
          config: {},
          credentials: { TEST_API_KEY: "" },
          hostEnv: { PATH: "/usr/bin" },
        }),
      Error,
    );
  } finally {
    await Deno.remove(root, { recursive: true });
  }
});

Deno.test("worker event parsing counts metrics and ignores malformed numeric fields", () => {
  const metrics = parseWorkerEvents([
    '{"type":"tool_use","part":{"tool":"reconstruct_get_task_context"}}',
    '{"type":"step_finish","part":{"cost":0.5,"tokens":{"input":10,"output":20,"reasoning":3,"cache":{"read":4}}}}',
    '{"type":"step_finish","part":{"cost":"not-a-number","tokens":{"input":"bad","output":null,"reasoning":1}}}',
    '{"type":"error","error":{"message":"boom"}}',
    "not json",
  ].join("\n"));
  assertEquals(metrics.toolCalls, 1);
  assertEquals(metrics.steps, 2);
  assertEquals(metrics.cost, 0.5);
  assertEquals(metrics.tokens, { input: 10, output: 20, reasoning: 4, cacheRead: 4 });
  assertEquals(metrics.errors.length, 1);
});
