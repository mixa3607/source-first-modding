import { z } from "zod";
import { runSfmToolsJson } from "../lib/sfm_tools.ts";

const extractSummarySchema = z.object({
  name: z.string(),
  slug: z.string(),
  propsCount: z.number().int(),
  passesCount: z.number().int(),
  variantsCount: z.number().int(),
  sourceSha256: z.string(),
  guid: z.string().nullable().optional(),
  assetPath: z.string().nullable().optional(),
});

const extractResultSchema = z.object({
  outDir: z.string(),
  shadersExtracted: z.number().int(),
  dxbcExtracted: z.number().int(),
  parseErrors: z.number().int(),
  decompiledOk: z.number().int(),
  decompiledFailed: z.number().int(),
  annotatedCount: z.number().int(),
  decompilerUsed: z.string().nullable().optional(),
  shaders: z.array(extractSummarySchema),
});

const variantCheckSchema = z.object({
  pass: z.number().int(),
  tag: z.string(),
  keywords: z.array(z.string()),
  passed: z.boolean(),
  vsCompileOk: z.boolean(),
  psCompileOk: z.boolean(),
  vsDxbcBytes: z.number().int(),
  psDxbcBytes: z.number().int(),
  origVsDxbcBytes: z.number().int().optional(),
  origPsDxbcBytes: z.number().int().optional(),
  linkageIssues: z.array(z.string()).nullable().optional(),
  missingBindings: z.array(z.string()).nullable().optional(),
  warpOk: z.boolean().nullable().optional(),
  warpTargetCount: z.number().int().nullable().optional(),
  warpMae: z.number().nullable().optional(),
  warpChannelMae: z.array(z.number()).nullable().optional(),
  warpDepthMae: z.number().nullable().optional(),
  warpMaxAbsErr: z.number().nullable().optional(),
  warpMatchRatio1e3: z.number().nullable().optional(),
  warpDiscardMismatches: z.number().int().nullable().optional(),
  warpNanMismatches: z.number().int().nullable().optional(),
  warpActivePixelsOrig: z.number().int().nullable().optional(),
  warpActivePixelsNew: z.number().int().nullable().optional(),
  warpWorstSample: z.string().nullable().optional(),
  bindingHints: z.array(z.string()).nullable().optional(),
  errors: z.array(z.string()),
});

const checkResultSchema = z.object({
  shader: z.string(),
  passed: z.boolean(),
  elapsedMs: z.number(),
  globalErrors: z.array(z.string()),
  variants: z.array(variantCheckSchema),
});

const decompileDxbcSchema = z.object({
  dxbcPath: z.string(),
  decompiledOk: z.boolean(),
  annotatedHlsl: z.string(),
});

const projectShaderInfoSchema = z.object({
  shaderName: z.string(),
  assetPath: z.string(),
  fullPath: z.string(),
  guid: z.string().nullable(),
  isDummy: z.boolean(),
});

const scanShadersSchema = z.object({
  projectDir: z.string(),
  staleDir: z.string().nullable(),
  shaders: z.array(projectShaderInfoSchema),
  dummyShaderNames: z.array(z.string()),
});

export type ShaderExtractResult = z.infer<typeof extractResultSchema>;
export type ShaderCheckResult = z.infer<typeof checkResultSchema>;
export type DecompileDxbcResult = z.infer<typeof decompileDxbcSchema>;
export type ProjectShaderInfo = z.infer<typeof projectShaderInfoSchema>;
export type ProjectShaderScanResult = z.infer<typeof scanShadersSchema>;

export async function extractShaders(options: {
  repoRoot: string;
  unityDatabase: string;
  primaryRoot: string;
  outDir: string;
  namePrefixes: string[];
  exactNames?: string[];
  decompiler: string | null;
  signal?: AbortSignal;
}): Promise<ShaderExtractResult> {
  const args = [
    "unity",
    "extract-shaders",
    "--unity-db",
    options.unityDatabase,
    "--primary-root",
    options.primaryRoot,
    "--out-dir",
    options.outDir,
  ];
  for (const prefix of options.namePrefixes) {
    args.push("--name-prefix", prefix);
  }
  for (const name of options.exactNames ?? []) {
    args.push("--shader", name);
  }
  if (options.decompiler) {
    args.push("--decompiler", options.decompiler);
  }

  const { data } = await runSfmToolsJson({
    repoRoot: options.repoRoot,
    args,
    schema: extractResultSchema,
    label: "Sfm.Tools unity extract-shaders",
    timeoutMs: 600_000,
    signal: options.signal,
  });
  return data;
}

export async function checkShader(options: {
  repoRoot: string;
  contractPath: string;
  shaderPath: string;
  unityDir: string | null;
  projectDir?: string | null;
  timeoutSeconds: number;
  dumpDxbcDir?: string;
  signal?: AbortSignal;
}): Promise<ShaderCheckResult> {
  const args = [
    "unity",
    "check-shader",
    "--contract",
    options.contractPath,
    "--shader",
    options.shaderPath,
    "--timeout",
    String(options.timeoutSeconds),
    "--repo-root",
    options.repoRoot,
  ];
  if (options.unityDir) {
    args.push("--unity-dir", options.unityDir);
  }
  if (options.projectDir) {
    args.push("--project-dir", options.projectDir);
  }
  if (options.dumpDxbcDir) {
    args.push("--dump-dxbc-dir", options.dumpDxbcDir);
  }

  const { data } = await runSfmToolsJson({
    repoRoot: options.repoRoot,
    args,
    schema: checkResultSchema,
    label: "Sfm.Tools unity check-shader",
    allowedExitCodes: [0, 1],
    timeoutMs: (options.timeoutSeconds + 30) * 1000,
    signal: options.signal,
  });
  return data;
}

export async function decompileDxbc(options: {
  repoRoot: string;
  dxbcPath: string;
  bindingsPath?: string;
  decompiler: string | null;
  signal?: AbortSignal;
}): Promise<DecompileDxbcResult> {
  const args = ["unity", "decompile-dxbc", "--dxbc", options.dxbcPath];
  if (options.bindingsPath) {
    args.push("--bindings", options.bindingsPath);
  }
  if (options.decompiler) {
    args.push("--decompiler", options.decompiler);
  }

  const { data } = await runSfmToolsJson({
    repoRoot: options.repoRoot,
    args,
    schema: decompileDxbcSchema,
    label: "Sfm.Tools unity decompile-dxbc",
    allowedExitCodes: [0, 1],
    signal: options.signal,
  });
  return data;
}

export async function scanProjectShaders(options: {
  repoRoot: string;
  projectDir: string;
  overridesDir?: string;
  signal?: AbortSignal;
}): Promise<ProjectShaderScanResult> {
  const args = [
    "unity",
    "scan-shaders",
    "--project",
    options.projectDir,
    "--repo-root",
    options.repoRoot,
  ];
  if (options.overridesDir) {
    args.push("--overrides-dir", options.overridesDir);
  }

  const { data } = await runSfmToolsJson({
    repoRoot: options.repoRoot,
    args,
    schema: scanShadersSchema,
    label: "Sfm.Tools unity scan-shaders",
    signal: options.signal,
  });
  return data;
}

export function formatCheckReport(report: ShaderCheckResult): string {
  const lines: string[] = [
    `[${report.passed ? "PASS" : "FAIL"}] ${report.shader} (${report.elapsedMs} ms)`,
  ];
  for (const err of report.globalErrors) {
    lines.push(`  [GLOBAL ERROR] ${err}`);
  }
  for (const v of report.variants) {
    const status = v.passed ? "PASS" : "FAIL";
    const ch = v.warpChannelMae && v.warpChannelMae.length === 4
      ? ` [R=${v.warpChannelMae[0]}, G=${v.warpChannelMae[1]}, B=${v.warpChannelMae[2]}, A=${v.warpChannelMae[3]}]`
      : "";
    const warp = v.warpMae !== undefined && v.warpMae !== null
      ? `warp=${v.warpOk ? "OK" : "FAIL"} rts=${v.warpTargetCount ?? 1} mae=${v.warpMae}${ch} depthMae=${
        v.warpDepthMae ?? 0
      } match=${((v.warpMatchRatio1e3 ?? 0) * 100).toFixed(2)}% px=${v.warpActivePixelsNew ?? 0}/${
        v.warpActivePixelsOrig ?? 0
      } discDiff=${v.warpDiscardMismatches ?? 0}`
      : "warp=skipped";
    const vsBytes = v.origVsDxbcBytes !== undefined ? `${v.vsDxbcBytes}/${v.origVsDxbcBytes}B` : `${v.vsDxbcBytes}B`;
    const psBytes = v.origPsDxbcBytes !== undefined ? `${v.psDxbcBytes}/${v.origPsDxbcBytes}B` : `${v.psDxbcBytes}B`;
    lines.push(
      `  [${status}] p${v.pass} ${v.tag} kws=${JSON.stringify(v.keywords)} | vs=${vsBytes} ps=${psBytes} | ${warp}`,
    );
    for (const err of v.errors) {
      lines.push(`         ! ${err}`);
    }
    if (!v.passed && v.bindingHints && v.bindingHints.length > 0) {
      for (const hint of v.bindingHints) {
        lines.push(`         ~ ${hint}`);
      }
    }
  }
  return lines.join("\n");
}
