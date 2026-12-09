import { parseCommonCli, runCli, withSignalAbort } from "../lib/cli.ts";
import { refreshCatalog, runBridge } from "./bridge.ts";
import { loadConfig } from "./config.ts";

const usage = `Usage: deno task run [serve|index] [options]

Bridge the game's Streamable HTTP MCP endpoint over stdio.

Commands:
  serve                 Run the stdio MCP bridge (default)
  index                 Refresh the cached tool catalog and exit

Options:
  --config <path>       Configuration file layered over appsettings.yaml (repeatable)
  --set <path=value>    Override a configuration value (repeatable)
  -h, --help            Show this help`;

if (import.meta.main) {
  Deno.exitCode = await runCli("mcp-bridge", usage, async (logger) => {
    const cli = parseCommonCli(Deno.args, {
      commands: ["serve", "index"] as const,
      defaultCommand: "serve",
    });
    if (cli.help) {
      console.log(usage);
      return 0;
    }

    const config = await loadConfig(cli.configs, cli.overrides);
    if (cli.command === "index") {
      await refreshCatalog(config);
      logger.info(`Refreshed catalog at ${config.cachePath}.`);
      return 0;
    }
    await withSignalAbort(logger, (signal) => runBridge(config, logger, signal));
    return 0;
  });
}
