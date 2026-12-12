import { parseCommonCli, runCli, withSignalAbort } from "../lib/cli.ts";
import { runBatch } from "./batch.ts";
import { loadConfig } from "./config.ts";

const usage = `Usage: deno task run [options]

Reconstruct Assembly-CSharp types in parallel with OpenCode workers and one shared reconstruction server.

Options:
  --config <path>       Configuration file layered over appsettings.yaml (repeatable)
  --set <path=value>    Override a configuration value (repeatable, YAML values)
  -h, --help            Show this help`;

if (import.meta.main) {
  Deno.exitCode = await runCli(
    "class-reconstruct",
    usage,
    async (logger) => {
      const cli = parseCommonCli(Deno.args);
      if (cli.help) {
        console.log(usage);
        return 0;
      }

      const config = await loadConfig(cli.configs, cli.overrides);
      const summary = await withSignalAbort(logger, (signal) =>
        runBatch({
          ...config,
          profiles: cli.configs,
          overrides: cli.overrides,
          hostEnv: Deno.env.toObject(),
          signal,
          progress: (message) => logger.info(message),
          warn: (message) => logger.warn(message),
        }));

      console.log(JSON.stringify(
        {
          batch: summary.batchDirectory,
          status: summary.status,
          counts: summary.counts,
          tasks: summary.tasks.map(({ fullType, status }) => ({ fullType, status })),
        },
        null,
        2,
      ));

      return summary.status === "passed" ? 0 : 1;
    },
    2,
  );
}
