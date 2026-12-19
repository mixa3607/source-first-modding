import { assertEquals, assertRejects, assertThrows } from "@std/assert";
import { join } from "@std/path";
import type { CallToolResult } from "@modelcontextprotocol/sdk/types.js";
import {
  idaPythonResponseSchema,
  parseIdaToolResult,
  unwrapIdaPythonResponse,
  wrapIdaPythonCode,
} from "../../lib/ida_mcp.ts";
import { loadConfig } from "../config.ts";

Deno.test("ida-db loadConfig resolves defaults, derives il2cppDb, and rejects missing required paths", async () => {
  const tempDir = await Deno.makeTempDir({ prefix: "sfm-ida-db-test-" });
  try {
    const binary = join(tempDir, "GameAssembly.dll");
    const scriptJson = join(tempDir, "script.json");
    const il2cppH = join(tempDir, "il2cpp.h");

    const config = await loadConfig([], [
      ["mcp.idaPro.url", "http://127.0.0.1:8737/mcp"],
      ["idaDb.binary", binary],
      ["idaDb.scriptJson", scriptJson],
      ["idaDb.il2cppH", il2cppH],
    ]);

    assertEquals(config.mcpUrl.href, "http://127.0.0.1:8737/mcp");
    assertEquals(config.binary, binary);
    assertEquals(config.scriptJson, scriptJson);
    assertEquals(config.il2cppH, il2cppH);
    assertEquals(config.il2cppDb, join(tempDir, "il2cpp.sqlite"));
    assertEquals(config.methodBatchSize, 25000);
    assertEquals(config.helperScript.endsWith("extracted/ida-db/apply_il2cpp.py"), true);

    await assertRejects(
      () =>
        loadConfig([], [
          ["mcp.idaPro.url", "http://127.0.0.1:8737/mcp"],
          ["idaDb.scriptJson", scriptJson],
          ["idaDb.il2cppH", il2cppH],
        ]),
      Error,
      "idaDb.binary",
    );
  } finally {
    await Deno.remove(tempDir, { recursive: true });
  }
});

Deno.test("ida_mcp rejects non-JSON execute_python payloads and detects Python errors", () => {
  const nonJson: CallToolResult = { content: [{ type: "text", text: "Server crashed" }] };
  assertThrows(() => parseIdaToolResult("execute_python", nonJson), Error, "non-JSON text");
  assertEquals(parseIdaToolResult("close_database", nonJson, true), { text: "Server crashed" });

  const emptyText: CallToolResult = { content: [{ type: "text", text: "" }] };
  assertThrows(() => parseIdaToolResult("execute_python", emptyText), Error, "non-JSON text");
  assertThrows(() => parseIdaToolResult("close_database", emptyText, true), Error, "non-JSON text");

  assertThrows(() => idaPythonResponseSchema.parse({}), Error);
  assertEquals(idaPythonResponseSchema.parse({ result: { ok: true } }).result, { ok: true });

  const wrapped = wrapIdaPythonCode("x = 2\nx + 3");
  assertEquals(wrapped.startsWith("def run(db):"), true);
  assertEquals(
    unwrapIdaPythonResponse({ result: { __sfm_ok__: true, value: 5 }, stderr: "RuntimeError: benign log line" }).result,
    5,
  );
  assertThrows(
    () => unwrapIdaPythonResponse({ result: { __sfm_ok__: false, error: "ValueError: boom\n" } }),
    Error,
    "IDA Python failed: ValueError: boom",
  );
});
