import { parseCommonCli, runCli, withSignalAbort } from "../lib/cli.ts";
import { runUnityBootstrap } from "./bootstrap.ts";
import { loadConfig } from "./config.ts";

const usage = `Usage: deno task run [options]

Bootstrap a standalone Unity Editor project from extracted/unity-assets, extracted/lowered-cs,
unity-project/template, and vendor/unity-plugins, then resolve UPM packages, rebind plugin GUIDs,
and verify clean Unity C# compilation.

Options:
  --config <path>       Configuration file layered over appsettings.yaml (repeatable)
  --set <path=value>    Override a configuration value (repeatable, YAML values)
  -h, --help            Show this help`;

if (import.meta.main) {
  Deno.exitCode = await runCli(
    "unity-project-bootstrap",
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
        (signal) => runUnityBootstrap(config, logger, signal),
      );

      console.log(JSON.stringify(summary, null, 2));

      if (summary.verifyCompile && (summary.verifyCompile.unityExitCode !== 0 || summary.verifyCompile.errors > 0)) {
        return 1;
      }
      return 0;
    },
    2,
  );
}
