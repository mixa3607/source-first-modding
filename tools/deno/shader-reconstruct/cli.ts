import { parseCommonCli, runCli, withSignalAbort } from "../lib/cli.ts";
import { loadConfig } from "./config.ts";
import { runShaderReconstructBatch } from "./reconstruct.ts";

const usage = `Usage: deno task run [options]

Run D3D11-WARP-verified agentic shader reconstruction via OpenCode + Sfm.Tools.

Options:
  --config <path>       Configuration file layered over appsettings.yaml (repeatable)
  --set <path=value>    Override a configuration value (repeatable, YAML values)
  -h, --help            Show this help`;

if (import.meta.main) {
  Deno.exitCode = await runCli(
    "shader-reconstruct",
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
        (signal) => runShaderReconstructBatch(config, Deno.env.toObject(), logger, signal),
      );

      console.log(JSON.stringify(
        {
          batch: summary.batchDirectory,
          status: summary.status,
          counts: summary.counts,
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
