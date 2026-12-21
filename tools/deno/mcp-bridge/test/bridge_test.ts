import { assert, assertEquals, assertRejects, assertStringIncludes } from "@std/assert";
import { Client } from "@modelcontextprotocol/sdk/client/index.js";
import { StdioClientTransport } from "@modelcontextprotocol/sdk/client/stdio.js";
import { join, resolve } from "@std/path";
import { loadConfig } from "../config.ts";

const componentDirectory = resolve(import.meta.dirname!, "..");
const cliPath = join(componentDirectory, "cli.ts");

const baseCatalog = {
  tools: [
    { name: "get_status", inputSchema: { type: "object" } },
    { name: "set_member", inputSchema: { type: "object" } },
  ],
};

Deno.test("loadConfig resolves configured instances via Sfm.Tools and rejects missing or unknown instances", async () => {
  const editor = await loadConfig([], [["mcpBridge.instance", "unity-editor"]]);
  assertEquals(editor.instance, "unity-editor");
  assert(editor.cachePath.endsWith("/.agents/plugins/unity-editor/tools.json"));

  const runtime = await loadConfig([], [["mcpBridge.instance", "unity-runtime"]]);
  assertEquals(runtime.instance, "unity-runtime");
  assertEquals(runtime.compileEvalTool, "execute_csharp");
  assert(runtime.cachePath.endsWith("/.agents/plugins/unity-runtime/tools.json"));

  await assertRejects(() => loadConfig([], []), Error, "Missing 'mcpBridge.instance'");
  await assertRejects(
    () => loadConfig([], [["mcpBridge.instance", "does-not-exist"]]),
    Error,
    "Unknown mcpBridge instance 'does-not-exist'",
  );
});

Deno.test("cache survives outages; reconnects work; lost mutation responses are not replayed; SIGTERM exits cleanly", async () => {
  const temp = await Deno.makeTempDir({ prefix: "mcp-bridge-test-" });
  const cachePath = join(temp, "tools.json");
  const cached = JSON.stringify(baseCatalog, null, 2) + "\n";
  await Deno.writeTextFile(cachePath, cached);
  const live = structuredClone(baseCatalog);
  live.tools.push({ name: "live_only", inputSchema: { type: "object" } });
  let online = false;
  let emptyCatalog = false;
  let initializationDelay = 0;
  let requests = 0;
  let mutations = 0;
  const fixture = Deno.serve({ hostname: "127.0.0.1", port: 0, onListen() {} }, async (request) => {
    requests++;
    assertEquals(request.headers.get("Authorization"), null);
    if (!online) return new Response("offline", { status: 503 });
    assertEquals(new URL(request.url).pathname, "/mcp");
    if (request.method === "GET") return new Response(null, { status: 405 });
    assertEquals(request.method, "POST");
    const message = await request.json();
    if (message.id === undefined) return new Response(null, { status: 202 });
    let result;
    if (message.method === "initialize") {
      if (initializationDelay) await new Promise((resolve) => setTimeout(resolve, initializationDelay));
      result = {
        protocolVersion: message.params.protocolVersion,
        capabilities: { tools: {} },
        serverInfo: { name: "fixture", version: "1" },
      };
    } else if (message.method === "tools/list") {
      result = emptyCatalog ? { tools: [] } : live;
    } else if (message.params.name === "set_member") {
      mutations++;
      return new Response("mutation applied, response lost", { status: 500 });
    } else {
      result = { content: [{ type: "text", text: "online" }] };
    }
    return Response.json({ jsonrpc: "2.0", id: message.id, result });
  });
  const { port } = fixture.addr;
  const upstreamUrl = `http://127.0.0.1:${port}/mcp`;
  const commonFlags = [
    "--set",
    "mcpBridge.instance=fixture",
    "--set",
    `mcpBridge.instances.fixture.cachePath=${cachePath}`,
    "--set",
    `mcpBridge.instances.fixture.upstreamUrl=${upstreamUrl}`,
  ];
  const serveArgs = ["run", "-A", cliPath, ...commonFlags];
  const indexArgs = ["run", "-A", cliPath, "index", ...commonFlags];
  let client = new Client({ name: "bridge-check", version: "1" });
  const connect = () =>
    client.connect(
      new StdioClientTransport({
        command: Deno.execPath(),
        args: serveArgs,
        cwd: componentDirectory,
        stderr: "inherit",
      }),
    );
  const index = () =>
    new Deno.Command(Deno.execPath(), {
      args: indexArgs,
      cwd: componentDirectory,
      stdout: "null",
      stderr: "null",
    }).output();
  try {
    await connect();
    assert(requests > 0, "Startup must attempt a refresh");
    assertEquals(await Deno.readTextFile(cachePath), cached);
    const count = requests;
    const catalog = await client.listTools();
    assertEquals(requests, count, "Listing must use the cache");
    const call = (name = "get_status") => client.callTool({ name, arguments: {} });
    const offline = await call();
    assertEquals(offline.isError, true);
    assertStringIncludes(JSON.stringify(offline.content), "The game's MCP server may still be starting");
    online = true;
    initializationDelay = 3500;
    assertEquals((await call()).content, [{ type: "text", text: "online" }]);
    initializationDelay = 0;
    assertEquals((await call("set_member")).isError, true);
    assertEquals(mutations, 1);
    online = false;
    assertEquals((await call()).isError, true);
    assertEquals(await client.listTools(), catalog);
    assertEquals(await Deno.readTextFile(cachePath), cached);
    online = true;
    assertEquals((await call()).content, [{ type: "text", text: "online" }]);
    await client.close();

    client = new Client({ name: "bridge-refresh-check", version: "1" });
    await connect();
    assertEquals(await client.listTools(), live);
    const updated = await Deno.readTextFile(cachePath);
    assertEquals(JSON.parse(updated), live);
    await client.close();
    assert((await index()).success);
    emptyCatalog = true;
    assertEquals((await index()).success, false);
    assertEquals(await Deno.readTextFile(cachePath), updated);
    emptyCatalog = false;
    online = false;
    assertEquals((await index()).success, false);
    assertEquals(await Deno.readTextFile(cachePath), updated);

    // Verify SIGTERM handler remains active after startup and exits cleanly with status 0.
    const child = new Deno.Command(Deno.execPath(), {
      args: serveArgs,
      cwd: componentDirectory,
      stdin: "piped",
      stdout: "piped",
      stderr: "piped",
    }).spawn();
    const writer = child.stdin.getWriter();
    const reader = child.stdout.getReader();
    try {
      await writer.write(
        new TextEncoder().encode(
          JSON.stringify({
            jsonrpc: "2.0",
            id: 1,
            method: "initialize",
            params: {
              protocolVersion: "2024-11-05",
              capabilities: {},
              clientInfo: { name: "sigterm-check", version: "1" },
            },
          }) + "\n",
        ),
      );
      const decoder = new TextDecoder();
      let response = "";
      while (!response.includes("\n")) {
        const { value, done } = await reader.read();
        if (done) throw new Error("Bridge exited before responding to initialize");
        response += decoder.decode(value, { stream: true });
      }
      assertStringIncludes(response, '"result"');

      child.kill("SIGTERM");
      const status = await child.status;
      assertEquals(status.code, 0);
    } finally {
      writer.releaseLock();
      reader.releaseLock();
      await child.stdin.close().catch(() => {});
      await child.stdout.cancel().catch(() => {});
      await child.stderr.cancel().catch(() => {});
    }
  } finally {
    await client.close();
    await fixture.shutdown();
    await Deno.remove(temp, { recursive: true });
  }
});
