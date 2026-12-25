import { z } from "zod";
import { runSfmToolsJson } from "../lib/sfm_tools.ts";

const MAX_ERRORS_PER_ITEM = 25;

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

const computeUavDiffSchema = z.object({
  name: z.string(),
  origSlot: z.number().int(),
  newSlot: z.number().int(),
  kind: z.string(),
  ok: z.boolean(),
  totalElements: z.number().int(),
  modifiedOrig: z.number().int(),
  modifiedNew: z.number().int(),
  bitwiseMismatches: z.number().int(),
  nanMismatches: z.number().int(),
  mae: z.number(),
  maxAbsErr: z.number(),
  matchRatio1e3: z.number(),
  counterOrig: z.number().int().nullable().optional(),
  counterNew: z.number().int().nullable().optional(),
  worstSample: z.string().nullable().optional(),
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
  gsCompileOk: z.boolean().nullable().optional(),
  gsDxbcBytes: z.number().int().nullable().optional(),
  origGsDxbcBytes: z.number().int().nullable().optional(),
  hsCompileOk: z.boolean().nullable().optional(),
  hsDxbcBytes: z.number().int().nullable().optional(),
  origHsDxbcBytes: z.number().int().nullable().optional(),
  dsCompileOk: z.boolean().nullable().optional(),
  dsDxbcBytes: z.number().int().nullable().optional(),
  origDsDxbcBytes: z.number().int().nullable().optional(),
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
  warpProbeMode: z.string().nullable().optional(),
  warpPsInvocationsOrig: z.number().nullable().optional(),
  warpPsInvocationsNew: z.number().nullable().optional(),
  warpUavDiffs: z.array(computeUavDiffSchema).nullable().optional(),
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

const computeExtractSummarySchema = z.object({
  name: z.string(),
  slug: z.string(),
  kernelsCount: z.number().int(),
  variantsCount: z.number().int(),
  kernelNames: z.array(z.string()),
  sourceSha256: z.string(),
  guid: z.string().nullable().optional(),
  assetPath: z.string(),
});

const computeExtractResultSchema = z.object({
  outDir: z.string(),
  computesExtracted: z.number().int(),
  dxbcExtracted: z.number().int(),
  decompiledOk: z.number().int(),
  decompiledFailed: z.number().int(),
  annotatedCount: z.number().int(),
  decompilerUsed: z.string().nullable().optional(),
  computes: z.array(computeExtractSummarySchema),
});

const computeKernelCheckSchema = z.object({
  kernel: z.string(),
  tag: z.string(),
  keywords: z.array(z.string()),
  passed: z.boolean(),
  csCompileOk: z.boolean(),
  csDxbcBytes: z.number().int(),
  origCsDxbcBytes: z.number().int(),
  threadGroupSizeOrig: z.array(z.number().int()).nullable().optional(),
  threadGroupSizeNew: z.array(z.number().int()).nullable().optional(),
  missingBindings: z.array(z.string()).nullable().optional(),
  warpOk: z.boolean().nullable().optional(),
  uavDiffs: z.array(computeUavDiffSchema).nullable().optional(),
  bindingHints: z.array(z.string()).nullable().optional(),
  errors: z.array(z.string()),
});

const computeCheckResultSchema = z.object({
  shader: z.string(),
  passed: z.boolean(),
  elapsedMs: z.number(),
  globalErrors: z.array(z.string()),
  kernels: z.array(computeKernelCheckSchema),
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

const remainingDummyShaderSchema = z.object({
  shaderName: z.string(),
  assetPath: z.string(),
  guid: z.string().nullable(),
});

const scanShadersSchema = z.object({
  projectDir: z.string(),
  staleDir: z.string().nullable(),
  shaders: z.array(projectShaderInfoSchema),
  dummyShaderNames: z.array(z.string()),
  dummyShaders: z.array(remainingDummyShaderSchema).nullable().optional(),
});

const projectComputeInfoSchema = z.object({
  computeName: z.string(),
  assetPath: z.string(),
  fullPath: z.string(),
  guid: z.string().nullable(),
  isDummy: z.boolean(),
});

const remainingDummyComputeSchema = z.object({
  computeName: z.string(),
  assetPath: z.string(),
  guid: z.string().nullable(),
});

const scanComputesSchema = z.object({
  projectDir: z.string(),
  staleDir: z.string().nullable(),
  computes: z.array(projectComputeInfoSchema),
  dummyComputeNames: z.array(z.string()),
  dummyComputes: z.array(remainingDummyComputeSchema),
});

const rebindResultSchema = z.object({
  projectDir: z.string(),
  dryRun: z.boolean(),
  computesRemapped: z.number().int(),
  dummyFilesRemoved: z.number().int(),
});

export type ShaderExtractResult = z.infer<typeof extractResultSchema>;
export type ShaderCheckResult = z.infer<typeof checkResultSchema>;
export type ComputeExtractResult = z.infer<typeof computeExtractResultSchema>;
export type ComputeCheckResult = z.infer<typeof computeCheckResultSchema>;
export type DecompileDxbcResult = z.infer<typeof decompileDxbcSchema>;
export type ProjectShaderInfo = z.infer<typeof projectShaderInfoSchema>;
export type ProjectShaderScanResult = z.infer<typeof scanShadersSchema>;
export type ProjectComputeInfo = z.infer<typeof projectComputeInfoSchema>;
export type ProjectComputeScanResult = z.infer<typeof scanComputesSchema>;
export type ComputeRebindResult = z.infer<typeof rebindResultSchema>;

export async function extractShaders(options: {
  repoRoot: string;
  unityDatabase: string;
  primaryRoot: string;
  outDir: string;
  namePrefixes: string[];
  exactNames?: string[];
  guids?: string[];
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
  for (const guid of options.guids ?? []) {
    args.push("--guid", guid);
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

export async function extractComputes(options: {
  repoRoot: string;
  unityDatabase: string;
  exportedProjectDir: string;
  outDir: string;
  exactNames?: string[];
  namePrefixes?: string[];
  guids?: string[];
  decompiler: string | null;
  signal?: AbortSignal;
}): Promise<ComputeExtractResult> {
  const args = [
    "unity",
    "extract-computes",
    "--unity-db",
    options.unityDatabase,
    "--exported-project",
    options.exportedProjectDir,
    "--out-dir",
    options.outDir,
  ];
  for (const name of options.exactNames ?? []) {
    args.push("--name", name);
  }
  for (const prefix of options.namePrefixes ?? []) {
    args.push("--name-prefix", prefix);
  }
  for (const guid of options.guids ?? []) {
    args.push("--guid", guid);
  }
  if (options.decompiler) {
    args.push("--decompiler", options.decompiler);
  }

  const { data } = await runSfmToolsJson({
    repoRoot: options.repoRoot,
    args,
    schema: computeExtractResultSchema,
    label: "Sfm.Tools unity extract-computes",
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
  graphicsTier?: number | null;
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
  if (options.graphicsTier !== undefined && options.graphicsTier !== null) {
    args.push("--graphics-tier", String(options.graphicsTier));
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

export async function checkCompute(options: {
  repoRoot: string;
  contractPath: string;
  computePath: string;
  unityDir: string | null;
  projectDir?: string | null;
  timeoutSeconds: number;
  dumpDxbcDir?: string;
  signal?: AbortSignal;
}): Promise<ComputeCheckResult> {
  const args = [
    "unity",
    "check-compute",
    "--contract",
    options.contractPath,
    "--compute",
    options.computePath,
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
    schema: computeCheckResultSchema,
    label: "Sfm.Tools unity check-compute",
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

export async function scanComputes(options: {
  repoRoot: string;
  projectDir: string;
  overridesDir?: string;
  signal?: AbortSignal;
}): Promise<ProjectComputeScanResult> {
  const args = [
    "unity",
    "scan-computes",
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
    schema: scanComputesSchema,
    label: "Sfm.Tools unity scan-computes",
    signal: options.signal,
  });
  return data;
}

export async function rebindComputes(options: {
  repoRoot: string;
  projectDir: string;
  dummyComputeDirs?: string[];
  signal?: AbortSignal;
}): Promise<ComputeRebindResult> {
  const args = [
    "unity",
    "rebind",
    "--project",
    options.projectDir,
    "--remap-computes",
  ];
  for (const dir of options.dummyComputeDirs ?? []) {
    args.push("--dummy-compute-dir", dir);
  }

  const { data } = await runSfmToolsJson({
    repoRoot: options.repoRoot,
    args,
    schema: rebindResultSchema,
    label: "Sfm.Tools unity rebind --remap-computes",
    signal: options.signal,
  });
  return data;
}

function appendCappedErrors(lines: string[], errors: readonly string[]): void {
  const shown = errors.slice(0, MAX_ERRORS_PER_ITEM);
  for (const err of shown) {
    lines.push(`         ! ${err}`);
  }
  if (errors.length > MAX_ERRORS_PER_ITEM) {
    lines.push(`         ! ... (+${errors.length - MAX_ERRORS_PER_ITEM} more errors)`);
  }
}

export function formatCheckReport(report: ShaderCheckResult): string {
  const lines: string[] = [
    `[${report.passed ? "PASS" : "FAIL"}] ${report.shader} (${report.elapsedMs} ms)`,
  ];
  for (const err of report.globalErrors) {
    lines.push(`  [GLOBAL ERROR] ${err}`);
  }
  for (const v of report.variants) {
    const compileFailed = !v.vsCompileOk || !v.psCompileOk ||
      v.gsCompileOk === false || v.hsCompileOk === false || v.dsCompileOk === false;
    const status = v.passed ? "PASS" : compileFailed ? "COMPILE FAIL" : "FAIL";
    const ch = v.warpChannelMae && v.warpChannelMae.length === 4
      ? ` [R=${v.warpChannelMae[0]}, G=${v.warpChannelMae[1]}, B=${v.warpChannelMae[2]}, A=${v.warpChannelMae[3]}]`
      : "";
    const probe = v.warpProbeMode ? ` probe=${v.warpProbeMode}` : "";
    const warp = v.warpMae !== undefined && v.warpMae !== null
      ? `warp=${v.warpOk ? "OK" : "FAIL"} rts=${v.warpTargetCount ?? 1} mae=${v.warpMae}${ch} depthMae=${
        v.warpDepthMae ?? 0
      } match=${((v.warpMatchRatio1e3 ?? 0) * 100).toFixed(2)}% px=${v.warpActivePixelsNew ?? 0}/${
        v.warpActivePixelsOrig ?? 0
      } discDiff=${v.warpDiscardMismatches ?? 0}${probe}`
      : "warp=skipped";

    const stages: string[] = [
      `vs=${v.origVsDxbcBytes !== undefined ? `${v.vsDxbcBytes}/${v.origVsDxbcBytes}B` : `${v.vsDxbcBytes}B`}`,
      `ps=${v.origPsDxbcBytes !== undefined ? `${v.psDxbcBytes}/${v.origPsDxbcBytes}B` : `${v.psDxbcBytes}B`}`,
    ];
    if (v.gsDxbcBytes !== undefined && v.gsDxbcBytes !== null) {
      stages.push(`gs=${v.origGsDxbcBytes != null ? `${v.gsDxbcBytes}/${v.origGsDxbcBytes}B` : `${v.gsDxbcBytes}B`}`);
    }
    if (v.hsDxbcBytes !== undefined && v.hsDxbcBytes !== null) {
      stages.push(`hs=${v.origHsDxbcBytes != null ? `${v.hsDxbcBytes}/${v.origHsDxbcBytes}B` : `${v.hsDxbcBytes}B`}`);
    }
    if (v.dsDxbcBytes !== undefined && v.dsDxbcBytes !== null) {
      stages.push(`ds=${v.origDsDxbcBytes != null ? `${v.dsDxbcBytes}/${v.origDsDxbcBytes}B` : `${v.dsDxbcBytes}B`}`);
    }

    lines.push(
      `  [${status}] p${v.pass} ${v.tag} kws=${JSON.stringify(v.keywords)} | ${stages.join(" ")} | ${warp}`,
    );
    if (v.warpWorstSample) {
      lines.push(`         worst: ${v.warpWorstSample}`);
    }
    appendCappedErrors(lines, v.errors);
    if (!v.passed && compileFailed && v.errors.length === 0) {
      lines.push(
        "         ! [INTERNAL] stage compile failed without error text (check Sfm.ShaderVerifier deserialization)",
      );
    }
    if (!v.passed && v.bindingHints && v.bindingHints.length > 0) {
      for (const hint of v.bindingHints) {
        lines.push(`         ~ ${hint}`);
      }
    }
  }
  return lines.join("\n");
}

export function formatComputeCheckReport(report: ComputeCheckResult): string {
  const lines: string[] = [
    `[${report.passed ? "PASS" : "FAIL"}] ${report.shader} (${report.elapsedMs} ms)`,
  ];
  for (const err of report.globalErrors) {
    lines.push(`  [GLOBAL ERROR] ${err}`);
  }
  for (const k of report.kernels) {
    const status = k.passed ? "PASS" : !k.csCompileOk ? "COMPILE FAIL" : "FAIL";
    const tgs = k.threadGroupSizeNew || k.threadGroupSizeOrig
      ? ` numthreads=${JSON.stringify(k.threadGroupSizeNew ?? [])}/${JSON.stringify(k.threadGroupSizeOrig ?? [])}`
      : "";
    const warp = k.warpOk !== undefined && k.warpOk !== null
      ? `warp=${k.warpOk ? "OK" : "FAIL"} uavs=${k.uavDiffs?.length ?? 0}`
      : "warp=skipped";
    lines.push(
      `  [${status}] ${k.kernel} (${k.tag}) kws=${
        JSON.stringify(k.keywords)
      } | cs=${k.csDxbcBytes}/${k.origCsDxbcBytes}B${tgs} | ${warp}`,
    );
    for (const u of k.uavDiffs ?? []) {
      const counter = u.counterOrig !== undefined && u.counterOrig !== null
        ? ` counter=${u.counterNew ?? 0}/${u.counterOrig}`
        : "";
      lines.push(
        `         uav ${u.name} (${u.kind}, u${u.newSlot}/orig u${u.origSlot}): ${
          u.ok ? "OK" : "FAIL"
        } mae=${u.mae} maxErr=${u.maxAbsErr} match=${
          (u.matchRatio1e3 * 100).toFixed(2)
        }% bitDiff=${u.bitwiseMismatches} mod=${u.modifiedNew}/${u.modifiedOrig}${counter}`,
      );
      if (u.worstSample) {
        lines.push(`           worst: ${u.worstSample}`);
      }
    }
    appendCappedErrors(lines, k.errors);
    if (!k.passed && !k.csCompileOk && k.errors.length === 0) {
      lines.push(
        "         ! [INTERNAL] compute compile failed without error text (check Sfm.ShaderVerifier deserialization)",
      );
    }
    if (!k.passed && k.bindingHints && k.bindingHints.length > 0) {
      for (const hint of k.bindingHints) {
        lines.push(`         ~ ${hint}`);
      }
    }
  }
  return lines.join("\n");
}
