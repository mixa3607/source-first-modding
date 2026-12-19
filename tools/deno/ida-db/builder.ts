import type { Logger } from "@std/log";
import { z } from "zod";
import { callIdaTool, connectIdaMcpClient, executeIdaPython, idaDatabaseLeaseSchema } from "../lib/ida_mcp.ts";
import type { IdaDbConfig } from "./config.ts";

const scriptMethodCountSchema = z.object({
  ScriptMethod: z.array(z.unknown()).default([]),
});

async function assertFileExists(path: string): Promise<void> {
  try {
    const stat = await Deno.stat(path);
    if (!stat.isFile) {
      throw new Error(`Expected regular file: ${path}`);
    }
  } catch (error) {
    throw new Error(`Missing required file: ${path}`, { cause: error });
  }
}

function buildBootstrapCode(helperPath: string, helperSource: string): string {
  return [
    "import sys, types",
    "_mod = types.ModuleType('apply_il2cpp')",
    `_mod.__file__ = ${JSON.stringify(helperPath)}`,
    "sys.modules['apply_il2cpp'] = _mod",
    `exec(compile(${JSON.stringify(helperSource)}, ${JSON.stringify(helperPath)}, 'exec'), _mod.__dict__)`,
    "apply_il2cpp = _mod",
    "apply_il2cpp.phase_begin()",
  ].join("\n");
}

function formatResult(value: unknown): string {
  return JSON.stringify(value);
}

export async function buildIdaDatabase(
  config: IdaDbConfig,
  logger: Logger,
  signal: AbortSignal,
): Promise<void> {
  await Promise.all([
    assertFileExists(config.binary),
    assertFileExists(config.scriptJson),
    assertFileExists(config.il2cppH),
    assertFileExists(config.dumpCs),
    assertFileExists(config.helperScript),
  ]);

  const [helperSource, scriptRaw] = await Promise.all([
    Deno.readTextFile(config.helperScript),
    Deno.readTextFile(config.scriptJson),
  ]);
  const totalMethods = scriptMethodCountSchema.parse(JSON.parse(scriptRaw)).ScriptMethod.length;

  signal.throwIfAborted();
  const startedAt = performance.now();

  await using resources = new AsyncDisposableStack();
  const { timeouts } = config;

  logger.info(`Opening ${config.binary} in IDA Pro 9.5 MCP (${config.mcpUrl})...`);
  const client = await connectIdaMcpClient(
    config.mcpUrl,
    { name: "sfm-ida-db-builder", version: "1.0" },
    timeouts.connectSec * 1000,
  );
  resources.defer(async () => {
    try {
      await client.close();
    } catch {
      // Best-effort transport teardown.
    }
  });

  const opened = idaDatabaseLeaseSchema.parse(
    await callIdaTool(
      client,
      "open_database",
      { path: config.binary, set_current: false },
      timeouts.openSec * 1000,
    ),
  );
  const instanceId = opened.instance_id;
  logger.info(`Opened instance ${instanceId} (backend=${opened.backend ?? "unknown"})`);

  resources.defer(async () => {
    try {
      await executeIdaPython(
        client,
        instanceId,
        "import sys\nif 'apply_il2cpp' in sys.modules:\n    sys.modules['apply_il2cpp']._STATE.clear()\n",
        timeouts.cleanupSec,
        (timeouts.cleanupSec + 30) * 1000,
      );
    } catch {
      // Best-effort state cleanup inside the IDA lease.
    }
    try {
      const closed = await callIdaTool(
        client,
        "close_database",
        { instance_id: instanceId },
        timeouts.closeSec * 1000,
      );
      logger.info(`Closed database: ${formatResult(closed)}`);
    } catch (error) {
      logger.warn(`close_database failed: ${String(error)}`);
    }
  });

  async function runPhase(label: string, code: string, timeoutSec: number): Promise<unknown> {
    signal.throwIfAborted();
    const httpTimeoutMs = Math.max(1_800_000, (timeoutSec + timeouts.httpGraceSec) * 1000);
    const response = await executeIdaPython(client, instanceId, code, timeoutSec, httpTimeoutMs);
    if (response.stdout) {
      logger.info(`[ida stdout] ${response.stdout.trimEnd()}`);
    }
    if (response.stderr) {
      logger.warn(`[ida stderr] ${response.stderr.trimEnd()}`);
    }
    logger.info(`Phase ${label}: ${formatResult(response.result)}`);
    return response.result;
  }

  await runPhase("begin", buildBootstrapCode(config.helperScript, helperSource), timeouts.beginSec);
  await runPhase(
    "parse_headers",
    `apply_il2cpp.phase_parse_headers(${JSON.stringify(config.il2cppH)})`,
    timeouts.parseHeadersSec,
  );
  await runPhase(
    "enums",
    `apply_il2cpp.phase_enums(${JSON.stringify(config.dumpCs)})`,
    timeouts.enumsSec,
  );
  await runPhase(
    "addresses",
    `apply_il2cpp.phase_addresses(${JSON.stringify(config.scriptJson)})`,
    timeouts.addressesSec,
  );

  for (let start = 0; start < totalMethods; start += config.methodBatchSize) {
    const end = Math.min(start + config.methodBatchSize, totalMethods);
    await runPhase(
      `methods [${start}:${end}]`,
      `apply_il2cpp.phase_methods(${JSON.stringify(config.scriptJson)}, ${start}, ${end})`,
      timeouts.methodsSec,
    );
  }

  await runPhase(
    "strings_and_metadata",
    `apply_il2cpp.phase_strings_and_metadata(${JSON.stringify(config.scriptJson)})`,
    timeouts.stringsMetadataSec,
  );
  await runPhase("pdata_functions", "apply_il2cpp.phase_pdata_functions()", timeouts.pdataSec);
  await runPhase("finish (auto_wait)", "apply_il2cpp.phase_finish()", timeouts.finishSec);

  signal.throwIfAborted();
  const saved = await callIdaTool(
    client,
    "save_database",
    { instance_id: instanceId },
    timeouts.saveSec * 1000,
  );
  logger.info(`Saved database: ${formatResult(saved)}`);

  const elapsedSec = ((performance.now() - startedAt) / 1000).toFixed(1);
  logger.info(`Total IDA build time: ${elapsedSec}s`);
}
