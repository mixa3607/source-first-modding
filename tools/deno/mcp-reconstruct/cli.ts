import { parseCommonCli, runCli, withSignalAbort } from "../lib/cli.ts";
import { startReconstructionServer } from "./server.ts";

const usage = `Usage: deno task serve [options]

Serve reconstruction evidence and candidate checks for a batch of candidates.

Options:
  --config <path>       Configuration file layered over appsettings.yaml (repeatable)
  --set <path=value>    Override a configuration value (repeatable)
  -h, --help            Show this help`;

function waitForAbort(signal: AbortSignal): Promise<void> {
  if (signal.aborted) return Promise.resolve();
  return new Promise((resolve) => {
    signal.addEventListener("abort", () => resolve(), { once: true });
  });
}

if (import.meta.main) {
  Deno.exitCode = await runCli("mcp-reconstruct", usage, async (logger) => {
    const cli = parseCommonCli(Deno.args);
    if (cli.help) {
      console.log(usage);
      return 0;
    }

    await withSignalAbort(logger, async (signal) => {
      await using batch = await startReconstructionServer({
        profiles: cli.configs,
        overrides: cli.overrides,
        signal,
        log: (level, message) => (level === "warn" ? logger.warn(message) : logger.info(message)),
      });
      logger.info(`Serving ${batch.tasks.length} candidate(s) on the loopback interface`);
      if (!signal.aborted) {
        console.log(JSON.stringify({ tasks: batch.tasks.map(({ connection }) => connection) }));
      }
      await waitForAbort(signal);
      logger.info("Stopped the reconstruction server");
    });
    return 0;
  });
}
