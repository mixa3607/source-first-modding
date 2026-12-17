import { join } from "@std/path";
import type { z } from "zod";

export interface RunSfmToolsJsonOptions<T> {
  repoRoot: string;
  args: string[];
  schema: z.ZodType<T>;
  allowedExitCodes?: readonly number[];
  cwd?: string;
  timeoutMs?: number;
  signal?: AbortSignal;
  label?: string;
}

export interface SfmToolsJsonResult<T> {
  exitCode: number;
  success: boolean;
  data: T;
  stderr: string;
}

const DEFAULT_TIMEOUT_MS = 120_000;

export function defaultSfmToolsLauncher(repoRoot: string): string {
  return join(repoRoot, "tools", "sfm-tools.sh");
}

export async function runSfmToolsJson<T>(
  options: RunSfmToolsJsonOptions<T>,
): Promise<SfmToolsJsonResult<T>> {
  const launcher = defaultSfmToolsLauncher(options.repoRoot);
  try {
    await Deno.stat(launcher);
  } catch (error) {
    if (error instanceof Deno.errors.NotFound) {
      throw new Error(`Missing Sfm.Tools launcher at ${launcher}.`);
    }
    throw error;
  }

  const allowedExitCodes = options.allowedExitCodes ?? [0];
  const label = options.label ?? `Sfm.Tools ${options.args[0] ?? ""}`.trim();
  const timeoutMs = options.timeoutMs ?? DEFAULT_TIMEOUT_MS;

  let commandSignal = options.signal;
  if (timeoutMs > 0) {
    const timeout = AbortSignal.timeout(timeoutMs);
    commandSignal = commandSignal ? AbortSignal.any([commandSignal, timeout]) : timeout;
  }

  const output = await new Deno.Command(launcher, {
    args: options.args,
    cwd: options.cwd,
    stdin: "null",
    stdout: "piped",
    stderr: "piped",
    signal: commandSignal,
  }).output();

  const decoder = new TextDecoder();
  const stdout = decoder.decode(output.stdout);
  const stderr = decoder.decode(output.stderr);

  if (!allowedExitCodes.includes(output.code)) {
    throw new Error(
      `${label} exited with ${output.code}: ${stderr.trim() || stdout.trim() || "(no output)"}`,
    );
  }

  let raw: unknown;
  try {
    raw = JSON.parse(stdout);
  } catch (error) {
    throw new Error(`Failed to parse ${label} JSON (${String(error)}): ${stdout.slice(0, 500)}`, { cause: error });
  }

  const data = options.schema.parse(raw);
  return { exitCode: output.code, success: output.success, data, stderr };
}
