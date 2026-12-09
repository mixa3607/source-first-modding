import { parseArgs } from "@std/cli/parse-args";
import { BaseHandler, getLogger, type Logger, setup } from "@std/log";
import { resolve } from "@std/path";
import { type Override, parseOverrideValue } from "./config.ts";

export class StderrHandler extends BaseHandler {
  override log(message: string): void {
    console.error(message);
  }
}

export class UsageError extends Error {}

export function configureLogging(name: string): Logger {
  setup({
    handlers: {
      stderr: new StderrHandler("INFO", {
        formatter: ({ levelName, msg }) => `${name} ${levelName} ${msg}`,
      }),
    },
    loggers: {
      [name]: { level: "INFO", handlers: ["stderr"] },
      default: { level: "INFO", handlers: ["stderr"] },
    },
  });
  return getLogger(name);
}

export function formatError(error: unknown): string {
  if (error instanceof SuppressedError) {
    return `${formatError(error.error)} (suppressed: ${formatError(error.suppressed)})`;
  }
  return error instanceof Error ? error.message : String(error);
}

export interface CommonCliSpec<Command extends string = never> {
  commands?: readonly Command[];
  defaultCommand?: Command;
}

export type ParsedCommonCli<Command extends string = never> =
  | { help: true }
  | { help: false; command: Command | undefined; configs: string[]; overrides: Override[] };

export function parseCommonCli<Command extends string = never>(
  args: string[],
  spec: CommonCliSpec<Command> = {},
): ParsedCommonCli<Command> {
  const flags = parseArgs(args, {
    boolean: ["help"],
    alias: { h: "help" },
    string: ["config", "set"],
    collect: ["config", "set"],
    unknown: (argument) => {
      if (argument.startsWith("-")) throw new UsageError(`Unexpected argument: ${argument}`);
      return true;
    },
  });

  if (flags.help) {
    if (flags._.length > 0 && (!spec.commands || flags._.length > 1)) {
      throw new UsageError(`Unexpected argument: ${String(flags._[0])}`);
    }
    return { help: true };
  }

  let command: Command | undefined = spec.defaultCommand;
  if (flags._.length > 0) {
    if (!spec.commands) {
      throw new UsageError(`Unexpected argument: ${String(flags._[0])}`);
    }
    if (flags._.length > 1) {
      throw new UsageError(`Unexpected argument: ${String(flags._[1])}`);
    }
    const candidate = String(flags._[0]);
    if (!spec.commands.includes(candidate as Command)) {
      throw new UsageError(`Unknown command: ${candidate} (expected ${spec.commands.join(" or ")})`);
    }
    command = candidate as Command;
  }

  const configs = (flags.config ?? []).map((value) => {
    const trimmed = value.trim();
    if (!trimmed) throw new UsageError("--config requires a path");
    return resolve(trimmed);
  });

  const overrides = parseSet(flags.set ?? []);
  return { help: false, command, configs, overrides };
}

export function parseSet(assignments: string[] = []): Override[] {
  return assignments.map((assignment) => {
    const separator = assignment.indexOf("=");
    const path = assignment.slice(0, separator).trim();
    if (separator <= 0 || !path) throw new UsageError(`--set expects path=value, got '${assignment}'`);
    return [path, parseOverrideValue(assignment.slice(separator + 1))];
  });
}

export async function withSignalAbort<T>(
  logger: Logger,
  run: (signal: AbortSignal) => Promise<T>,
): Promise<T> {
  const controller = new AbortController();
  using listeners = new DisposableStack();
  for (const signal of ["SIGINT", "SIGTERM"] as const) {
    const stop = () => {
      if (controller.signal.aborted) return;
      logger.info(`Received ${signal}; shutting down...`);
      controller.abort();
    };
    Deno.addSignalListener(signal, stop);
    listeners.defer(() => Deno.removeSignalListener(signal, stop));
  }
  return await run(controller.signal);
}

export async function runCli(
  name: string,
  usage: string,
  main: (logger: Logger) => Promise<number>,
  errorExitCode = 1,
): Promise<number> {
  const logger = configureLogging(name);
  try {
    return await main(logger);
  } catch (error) {
    if (error instanceof UsageError) {
      console.error(`${error.message}\n\n${usage}`);
      return 2;
    }
    logger.error(formatError(error));
    return errorExitCode;
  }
}
