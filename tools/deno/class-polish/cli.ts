import { parseCommonCli, runCli, withSignalAbort } from "../lib/cli.ts";
import { loadConfig } from "./config.ts";
import { runPolishBatch } from "./polish.ts";

const usage = `Usage: deno task run [options]

Run IL-verified cross-class polish (local/parameter renames and domain XML comments) on Assembly-CSharp files.

Options:
  --config <path>       Configuration file layered over appsettings.yaml (repeatable)
  --set <path=value>    Override a configuration value (repeatable, YAML values)
  -h, --help            Show this help`;

if (import.meta.main) {
  Deno.exitCode = await runCli(
    "class-polish",
    usage,
    async (logger) => {
      const cli = parseCommonCli(Deno.args);
      if (cli.help) {
        console.log(usage);
        return 0;
      }

      const config = await loadConfig(cli.configs, cli.overrides);
      const summary = await withSignalAbort(
        logger,
        (signal) => runPolishBatch(config, Deno.env.toObject(), logger, signal),
      );

      console.log(JSON.stringify(
        {
          batch: summary.batchDirectory,
          status: summary.status,
          counts: summary.counts,
          totals: summary.totals,
          durationMs: summary.durationMs,
        },
        null,
        2,
      ));

      return summary.status === "passed" ? 0 : 1;
    },
    2,
  );
}
