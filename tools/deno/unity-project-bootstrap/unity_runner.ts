import { ensureDir } from "@std/fs/ensure-dir";
import type { Logger } from "@std/log";
import { join } from "@std/path";
import { z } from "zod";
import { runSfmToolsJson } from "../lib/sfm_tools.ts";
import type { UnityBootstrapConfig } from "./config.ts";
import { exists } from "./fs_ops.ts";

const jsonObjectSchema = z.record(z.string(), z.unknown());
const parseLogSchema = z.looseObject({
  totalErrors: z.number(),
  totalWarnings: z.number(),
  errorsByCode: z.array(z.unknown()).default([]),
});

export interface RebindReport {
  label: string;
  exitCode: number;
  summary: Record<string, unknown>;
}

export interface CompileLogReport {
  unityExitCode: number;
  errors: number;
  warnings: number;
  sampleErrors: unknown[];
}

export async function runChecked(
  cmd: string,
  args: string[],
  options: { cwd?: string; env?: Record<string, string>; allowNonZero?: boolean; signal?: AbortSignal } = {},
): Promise<{ code: number; stdout: string; stderr: string }> {
  const command = new Deno.Command(cmd, {
    args,
    cwd: options.cwd,
    env: options.env,
    stdin: "null",
    stdout: "piped",
    stderr: "piped",
    signal: options.signal,
  });
  const output = await command.output();
  const stdout = new TextDecoder().decode(output.stdout);
  const stderr = new TextDecoder().decode(output.stderr);
  if (!output.success && !options.allowNonZero) {
    throw new Error(
      `Command failed (exit ${output.code}): ${cmd} ${args.join(" ")}\n${stderr || stdout}`.trim(),
    );
  }
  return { code: output.code, stdout, stderr };
}

export async function syncDirectory(
  src: string,
  dest: string,
  dryRun: boolean,
  logger: Logger,
  signal?: AbortSignal,
  excludes: readonly string[] = [],
): Promise<void> {
  logger.info(`Syncing ${src} -> ${dest}`);
  if (dryRun) return;
  await ensureDir(dest);
  // Use -rlt (avoid ext4 -> NTFS drvfs chmod/chown overhead) for fast incremental sync.
  const args = ["-rlt", "--exclude=.git"];
  for (const pattern of excludes) {
    args.push(`--exclude=${pattern}`);
  }
  args.push(`${src}/`, `${dest}/`);
  await runChecked("rsync", args, { signal });
}

async function toWslPathIfWindows(path: string): Promise<string> {
  if (!/^[A-Za-z]:[\\/]/.test(path)) return path;
  const res = await runChecked("wslpath", ["-u", path]);
  return res.stdout.trim();
}

export async function detectUnityExe(config: UnityBootstrapConfig): Promise<string> {
  if (config.unityExe) {
    const resolved = await toWslPathIfWindows(config.unityExe);
    if (!(await exists(resolved))) {
      throw new Error(`Configured unityProject.unityExe not found: ${resolved}`);
    }
    return resolved;
  }

  const envUnityExe = Deno.env.get("UNITY_EXE")?.trim();
  if (envUnityExe) {
    const resolved = await toWslPathIfWindows(envUnityExe);
    if (!(await exists(resolved))) {
      throw new Error(`UNITY_EXE environment variable points to a missing file: ${resolved}`);
    }
    return resolved;
  }

  throw new Error(
    `Unity ${config.game.unityVersion} executable is not configured. Set unityProject.unityExe in game.local.yaml or UNITY_EXE.`,
  );
}

async function runSfmJsonCommand(
  config: UnityBootstrapConfig,
  label: string,
  subcommandArgs: string[],
  signal?: AbortSignal,
): Promise<RebindReport> {
  const args = [...subcommandArgs];
  if (config.dryRun) args.push("--dry-run");
  const { exitCode, data } = await runSfmToolsJson({
    repoRoot: config.repoRoot,
    args,
    schema: jsonObjectSchema,
    allowedExitCodes: [0, 1],
    signal,
    label: `Sfm.Tools ${label}`,
  });
  return { label, exitCode, summary: data };
}

export function runSfmRebind(
  config: UnityBootstrapConfig,
  label: string,
  extraArgs: string[],
  signal?: AbortSignal,
): Promise<RebindReport> {
  return runSfmJsonCommand(config, label, ["unity", "rebind", "--project", config.targetDir, ...extraArgs], signal);
}

export function runSfmFixSerializeRefs(
  config: UnityBootstrapConfig,
  signal?: AbortSignal,
): Promise<RebindReport> {
  return runSfmJsonCommand(
    config,
    "fix-serialize-refs",
    ["unity", "fix-serialize-refs", "--project", config.targetDir],
    signal,
  );
}

export async function runUnityCompile(
  targetDir: string,
  dryRun: boolean,
  signal?: AbortSignal,
  unityExe?: string,
): Promise<number> {
  if (dryRun) return 0;
  const unitySh = join(targetDir, "Tools", "unity.sh");
  const res = await runChecked("bash", [unitySh, "compile"], {
    cwd: targetDir,
    env: unityExe ? { UNITY_EXE: unityExe } : undefined,
    allowNonZero: true,
    signal,
  });
  return res.code;
}

export async function assertNoUpmResolutionErrors(targetDir: string, dryRun: boolean): Promise<void> {
  if (dryRun) return;
  const logPath = join(targetDir, "Logs", "batch-compile.log");
  if (!(await exists(logPath))) return;
  const logText = await Deno.readTextFile(logPath);
  const errIdx = logText.indexOf("An error occurred while resolving packages:");
  if (errIdx !== -1) {
    const snippet = logText.slice(errIdx, errIdx + 600).split(/\r?\n/).slice(0, 8).join("\n");
    throw new Error(`Unity Package Manager failed to resolve packages:\n${snippet}`);
  }
}

export async function runSfmParseLog(
  config: UnityBootstrapConfig,
  unityExitCode: number,
  signal?: AbortSignal,
): Promise<CompileLogReport> {
  if (config.dryRun) {
    return { unityExitCode: 0, errors: 0, warnings: 0, sampleErrors: [] };
  }
  const logPath = join(config.targetDir, "Logs", "batch-compile.log");
  const { data } = await runSfmToolsJson({
    repoRoot: config.repoRoot,
    args: ["unity", "parse-log", "--log", logPath],
    schema: parseLogSchema,
    allowedExitCodes: [0, 1],
    signal,
    label: "Sfm.Tools unity parse-log",
  });
  return {
    unityExitCode,
    errors: data.totalErrors,
    warnings: data.totalWarnings,
    sampleErrors: data.errorsByCode,
  };
}
