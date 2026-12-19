import type { Logger } from "@std/log";
import { z } from "zod";
import {
  callIdaTool,
  closeIdaMcpClient,
  connectIdaMcpClient,
  executeIdaPython,
  idaDatabaseLeaseSchema,
} from "../lib/ida_mcp.ts";
import { assertFileExists } from "../lib/paths.ts";
import type { IdaDbConfig } from "./config.ts";

const phaseResultSchema = z.record(z.string(), z.unknown());
const addressesResultSchema = z.object({
  total_methods: z.number().int().nonnegative(),
}).passthrough();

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
    assertFileExists(config.il2cppDb),
    assertFileExists(config.helperScript),
  ]);

  const helperSource = await Deno.readTextFile(config.helperScript);

  signal.throwIfAborted();
  const startedAt = performance.now();

  await using resources = new AsyncDisposableStack();
  const { timeouts } = config;

  logger.info(`Opening ${config.binary} in IDA Pro 9.5 MCP (${config.mcpUrl})...`);
  const client = await connectIdaMcpClient(
    config.mcpUrl,
    { name: "sfm-ida-db-builder", version: "1.0" },
    timeouts.connectSec * 1000,
    signal,
  );
  resources.defer(() => closeIdaMcpClient(client));

  const opened = idaDatabaseLeaseSchema.parse(
    await callIdaTool(
      client,
      "open_database",
      { path: config.binary, set_current: false },
      timeouts.openSec * 1000,
      { signal },
    ),
  );
  const instanceId = opened.instance_id;
  logger.info(`Opened instance ${instanceId} (backend=${opened.backend ?? "unknown"})`);

  resources.defer(async () => {
    if (!signal.aborted) {
      try {
        await executeIdaPython(
          client,
          instanceId,
          "import sys\nif 'apply_il2cpp' in sys.modules:\n    sys.modules['apply_il2cpp'].phase_cleanup()\n",
          timeouts.cleanupSec,
          (timeouts.cleanupSec + timeouts.httpGraceSec) * 1000,
        );
      } catch {
        // Best-effort state cleanup inside the IDA lease.
      }
    }
    try {
      const closed = await callIdaTool(
        client,
        "close_database",
        { instance_id: instanceId },
        timeouts.closeSec * 1000,
        { allowRawText: true },
      );
      logger.info(`Closed database: ${formatResult(closed)}`);
    } catch (error) {
      logger.warn(`close_database failed: ${String(error)}`);
    }
  });

  async function runPhase<T>(
    label: string,
    code: string,
    timeoutSec: number,
    schema: z.ZodType<T>,
  ): Promise<T> {
    signal.throwIfAborted();
    const httpTimeoutMs = (timeoutSec + timeouts.httpGraceSec) * 1000;
    const response = await executeIdaPython(client, instanceId, code, timeoutSec, httpTimeoutMs, signal);
    const stdout = response.stdout?.trim();
    if (stdout) {
      logger.info(`[ida stdout] ${stdout}`);
    }
    const stderr = response.stderr?.trim();
    if (stderr) {
      logger.warn(`[ida stderr] ${stderr}`);
    }
    const parsed = schema.parse(response.result);
    logger.info(`Phase ${label}: ${formatResult(parsed)}`);
    return parsed;
  }

  await runPhase("begin", buildBootstrapCode(config.helperScript, helperSource), timeouts.beginSec, phaseResultSchema);
  await runPhase(
    "parse_headers",
    `apply_il2cpp.phase_parse_headers(${JSON.stringify(config.il2cppH)})`,
    timeouts.parseHeadersSec,
    phaseResultSchema,
  );
  await runPhase(
    "enums",
    `apply_il2cpp.phase_enums(${JSON.stringify(config.il2cppDb)})`,
    timeouts.enumsSec,
    phaseResultSchema,
  );
  const addressesResult = await runPhase(
    "addresses",
    `apply_il2cpp.phase_addresses(${JSON.stringify(config.scriptJson)})`,
    timeouts.addressesSec,
    addressesResultSchema,
  );

  for (let start = 0; start < addressesResult.total_methods; start += config.methodBatchSize) {
    const end = Math.min(start + config.methodBatchSize, addressesResult.total_methods);
    await runPhase(
      `methods [${start}:${end}]`,
      `apply_il2cpp.phase_methods(${JSON.stringify(config.scriptJson)}, ${start}, ${end})`,
      timeouts.methodsSec,
      phaseResultSchema,
    );
  }

  await runPhase(
    "strings_and_metadata",
    `apply_il2cpp.phase_strings_and_metadata(${JSON.stringify(config.scriptJson)})`,
    timeouts.stringsMetadataSec,
    phaseResultSchema,
  );
  await runPhase("pdata_functions", "apply_il2cpp.phase_pdata_functions()", timeouts.pdataSec, phaseResultSchema);
  await runPhase("finish (auto_wait)", "apply_il2cpp.phase_finish()", timeouts.finishSec, phaseResultSchema);

  signal.throwIfAborted();
  const saved = await callIdaTool(
    client,
    "save_database",
    { instance_id: instanceId },
    timeouts.saveSec * 1000,
    { signal, allowRawText: true },
  );
  logger.info(`Saved database: ${formatResult(saved)}`);

  const elapsedSec = ((performance.now() - startedAt) / 1000).toFixed(1);
  logger.info(`Total IDA build time: ${elapsedSec}s`);
}
