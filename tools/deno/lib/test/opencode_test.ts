import { assert, assertEquals, assertRejects, assertThrows } from "@std/assert";
import { join } from "@std/path";
import { createIncrementalSummaryWriter } from "../opencode/batch.ts";
import {
  buildSlotPermissions,
  credentialEnvNames,
  parseModelRef,
  type ProvidersMap,
  renderTemplate,
  resolveProviderCredentials,
  validateModelSelection,
} from "../opencode/config.ts";
import {
  buildClientEnvironment,
  buildServerEnvironment,
  classifyFatalProviderEvent,
  parseWorkerEvents,
} from "../opencode/process.ts";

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

Deno.test("model validation checks provider, model, variant effort, and credentials", () => {
  const provider = validateModelSelection(testProviders, parseModelRef("nous/deepseek/deepseek-v4.1-flash-1017#high"));
  assertEquals(credentialEnvNames(provider), ["NOUS_API_KEY"]);

  assertThrows(
    () => validateModelSelection(testProviders, parseModelRef("nous/deepseek/deepseek-v4.1-flash-1017#ultra")),
    Error,
    "not supported",
  );
  assertThrows(() => parseModelRef("missing-slash"), Error);
  assertThrows(() => parseModelRef("nous /model"), Error);

  assertEquals(
    resolveProviderCredentials(provider, { NOUS_API_KEY: "from-config" }, { NOUS_API_KEY: "from-host" }),
    { NOUS_API_KEY: "from-config" },
  );
  assertEquals(
    resolveProviderCredentials(provider, {}, { NOUS_API_KEY: "from-host" }),
    { NOUS_API_KEY: "from-host" },
  );
  assertThrows(() => resolveProviderCredentials(provider, {}, {}), Error, "NOUS_API_KEY");
});

Deno.test("server and client children receive private allowlisted environments separated from workDir", async () => {
  const root = await Deno.makeTempDir({ prefix: "deno-lib-opencode-" });
  const workDir = join(root, "work");
  const runtimeDir = join(root, "runtime");
  await Deno.mkdir(workDir);
  await Deno.mkdir(runtimeDir);
  try {
    const serverEnv = await buildServerEnvironment({
      workDir,
      runtimeDir,
      credentials: { TEST_API_KEY: "credential-value-123456" },
      hostEnv: {
        PATH: "/usr/bin:/bin",
        OPENCODE_SESSION_ID: "must-not-leak",
        HTTPS_PROXY: "http://proxy.local:8080",
      },
    });
    assertEquals(serverEnv.TEST_API_KEY, "credential-value-123456");
    assertEquals(serverEnv.OPENCODE_DISABLE_AUTOUPDATE, "1");
    assertEquals(serverEnv.HTTPS_PROXY, "http://proxy.local:8080");
    assertEquals(serverEnv.PWD, workDir);
    assert(serverEnv.HOME.startsWith(runtimeDir));
    assert(serverEnv.XDG_CONFIG_HOME.startsWith(runtimeDir));
    assert(!("OPENCODE_SESSION_ID" in serverEnv));

    const clientEnv = await buildClientEnvironment({
      workDir,
      runtimeDir,
      server: { url: "http://127.0.0.1:4321", password: "server-secret-password" },
      hostEnv: {
        PATH: "/usr/bin:/bin",
        OPENCODE_SESSION_ID: "must-not-leak",
        TEST_API_KEY: "must-not-leak-to-client",
      },
    });
    assertEquals(clientEnv.OPENCODE_SERVER_PASSWORD, "server-secret-password");
    assert(!("TEST_API_KEY" in clientEnv));
    assert(!("OPENCODE_SESSION_ID" in clientEnv));

    await assertRejects(
      () =>
        buildServerEnvironment({
          workDir,
          runtimeDir,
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

Deno.test("classifyFatalProviderEvent detects quota, auth, and excessive retry waits while allowing short retries", () => {
  const quotaLine = JSON.stringify({
    type: "error",
    error: { type: "provider.quota", status: 429, message: "Free usage limit reached" },
  });
  assert(classifyFatalProviderEvent(quotaLine)?.includes("provider.quota"));

  const regionLine = JSON.stringify({
    type: "error",
    error: { type: "provider.auth", status: 403, message: "This model is not available in your country" },
  });
  assert(classifyFatalProviderEvent(regionLine)?.includes("provider.auth"));

  const longRetryLine = JSON.stringify({
    type: "retry",
    attempt: 2,
    error: { type: "provider.rate-limit", status: 429, message: "Rate limit exceeded", retryAfterMs: 15_230_000 },
  });
  assert(classifyFatalProviderEvent(longRetryLine)?.includes("exceeds limit"));

  const shortRetryLine = JSON.stringify({
    type: "retry",
    attempt: 1,
    error: { type: "provider.rate-limit", status: 429, message: "Rate limit exceeded", retryAfterMs: 5_000 },
  });
  assertEquals(classifyFatalProviderEvent(shortRetryLine), null);
  assert(classifyFatalProviderEvent(shortRetryLine, { remainingTimeoutMs: 2_000 })?.includes("exceeds limit"));

  const genericErrorLine = JSON.stringify({
    type: "error",
    error: { type: "provider.invalid-request", status: 400, message: "transient bad request" },
  });
  assertEquals(classifyFatalProviderEvent(genericErrorLine), null);
});

Deno.test("renderTemplate supports Liquid conditionals without HTML escaping and rejects unknown variables", () => {
  const tpl = "Type `{{fullType}}` in `{{file}}`.{%- if prev %}\nRef: `{{prev}}`{%- endif %}";
  assertEquals(
    renderTemplate(tpl, { fullType: "List<int>", file: "slot-1/Candidate.cs", prev: null }),
    "Type `List<int>` in `slot-1/Candidate.cs`.",
  );
  assertEquals(
    renderTemplate(tpl, { fullType: "List<int>", file: "slot-1/Candidate.cs", prev: "slot-1/PreviousOverride.cs" }),
    "Type `List<int>` in `slot-1/Candidate.cs`.\nRef: `slot-1/PreviousOverride.cs`",
  );
  assertThrows(() => renderTemplate("Hello {{missingVar}}", {}), Error);

  const perms = buildSlotPermissions({
    slotDir: "/tmp/slot-1",
    editableRelPath: "slot-1/Candidate.cs",
    editablePath: "/tmp/slot-1/Candidate.cs",
    readOnlyRoot: "/tmp/ref",
    extraReadPaths: ["slot-1/PreviousOverride.cs", "/tmp/slot-1/PreviousOverride.cs"],
    mcpServerName: "reconstruct_1",
  });
  assert(perms.some((p) => p.action === "read" && p.resource === "slot-1/PreviousOverride.cs" && p.effect === "allow"));
  assert(!perms.some((p) => p.action === "edit" && p.resource === "slot-1/PreviousOverride.cs"));
});

Deno.test("createIncrementalSummaryWriter serializes atomic writes, warns on intermediate failure, and throws on final failure", async () => {
  const root = await Deno.makeTempDir({ prefix: "deno-lib-summary-writer-" });
  try {
    const summaryPath = join(root, "summary.json");
    const warnings: string[] = [];
    const writer = createIncrementalSummaryWriter<{ count: number }>(summaryPath, {
      warn: (message) => warnings.push(message),
    });

    await Promise.all([
      writer.writeIntermediate(() => ({ count: 1 })),
      writer.writeIntermediate(() => ({ count: 2 })),
    ]);
    assertEquals(JSON.parse(await Deno.readTextFile(summaryPath)), { count: 2 });
    assertEquals(warnings, []);

    const finalSnapshot = await writer.writeFinal(() => ({ count: 3 }));
    assertEquals(finalSnapshot, { count: 3 });
    assertEquals(JSON.parse(await Deno.readTextFile(summaryPath)), { count: 3 });

    const missingPath = join(root, "missing-dir", "summary.json");
    const failingWriter = createIncrementalSummaryWriter<{ count: number }>(missingPath, {
      warn: (message) => warnings.push(message),
    });
    await failingWriter.writeIntermediate(() => ({ count: 1 }));
    assertEquals(warnings.length, 1);
    assert(warnings[0].includes("Failed to write intermediate summary.json"));
    await assertRejects(() => failingWriter.writeFinal(() => ({ count: 2 })), Error);
  } finally {
    await Deno.remove(root, { recursive: true });
  }
});
