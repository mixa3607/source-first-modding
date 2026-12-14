import { parseCommonCli, runCli, withSignalAbort } from "../lib/cli.ts";
import { checkDocs } from "./checker.ts";
import { loadConfig } from "./config.ts";

const usage = `Usage: deno task run [options]

Validate repository Markdown files: Mermaid diagram syntax, relative links,
heading anchors, reference links, unclosed code fences, and YAML frontmatter.

Options:
  --config <path>       Configuration file layered over appsettings.yaml (repeatable)
  --set <path=value>    Override a configuration value (repeatable)
  -h, --help            Show this help`;

if (import.meta.main) {
  Deno.exitCode = await runCli(
    "docs-check",
    usage,
    async (logger) => {
      const cli = parseCommonCli(Deno.args);
      if (cli.help) {
        console.log(usage);
        return 0;
      }

      const config = await loadConfig(cli.configs, cli.overrides);
      const report = await withSignalAbort(logger, () => checkDocs(config));
      console.log(JSON.stringify(report, null, 2));

      if (!report.passed) {
        for (const issue of report.issues) {
          logger.error(`${issue.file}:${issue.line} [${issue.rule}] ${issue.message}`);
        }
        return 1;
      }

      logger.info(
        `Passed: ${report.filesChecked} file(s), ${report.linksChecked} link(s), ${report.mermaidBlocksChecked} Mermaid block(s).`,
      );
      return 0;
    },
    2,
  );
}
