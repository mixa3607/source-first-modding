import { parseCommonCli, runCli, withSignalAbort } from "../lib/cli.ts";
import { buildIdaDatabase } from "./builder.ts";
import { loadConfig } from "./config.ts";

const usage = `Usage: deno task run [options]

Build an IDA Pro 9.5 .i64 database for GameAssembly.dll via ida-mcp and apply
Il2CppDumper types, enums, method names, strings, metadata, and PE .pdata functions.

Options:
  --config <path>       Configuration file layered over appsettings.yaml (repeatable)
  --set <path=value>    Override a configuration value (repeatable, YAML values)
  -h, --help            Show this help`;

if (import.meta.main) {
  Deno.exitCode = await runCli(
    "ida-db",
    usage,
    async (logger) => {
      const cli = parseCommonCli(Deno.args);
      if (cli.help) {
        console.log(usage);
        return 0;
      }

      const config = await loadConfig(cli.configs, cli.overrides);
      await withSignalAbort(logger, (signal) => buildIdaDatabase(config, logger, signal));
      return 0;
    },
    2,
  );
}
