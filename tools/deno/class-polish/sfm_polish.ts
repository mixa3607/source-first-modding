import { z } from "zod";
import { runSfmToolsJson } from "../lib/sfm_tools.ts";

const scanFileEntrySchema = z.object({
  relativePath: z.string(),
  absolutePath: z.string(),
  primaryType: z.string(),
  isOverride: z.boolean(),
  lineCount: z.number(),
  uninformativeLocals: z.number(),
  uninformativeParameters: z.number(),
  totalUninformative: z.number(),
  sampleCounts: z.record(z.string(), z.number()),
});

const scanResultSchema = z.object({
  totalFiles: z.number(),
  overrideFiles: z.number(),
  filesWithUninformative: z.number(),
  entries: z.array(scanFileEntrySchema),
});

const symbolCandidateSchema = z.object({
  type: z.string(),
  method: z.string(),
  parameterTypes: z.array(z.string()),
  kind: z.string(),
  name: z.string(),
  symbolType: z.string(),
  line: z.number(),
  isUninformative: z.boolean(),
  renameAllowed: z.boolean(),
  disallowReason: z.string().nullable(),
});

const neighborTypeInfoSchema = z.object({
  fullType: z.string(),
  relativePath: z.string(),
  absolutePath: z.string(),
});

const incomingNeighborInfoSchema = z.object({
  fullType: z.string(),
  relativePath: z.string(),
  absolutePath: z.string(),
  referenceCount: z.number(),
});

const memberSummaryTargetSchema = z.object({
  target: z.string(),
  type: z.string(),
  name: z.string(),
  parameterTypes: z.array(z.string()).nullable(),
  line: z.number(),
  hasDocComment: z.boolean(),
});

const inspectResultSchema = z.object({
  targetFile: z.string(),
  relativePath: z.string(),
  types: z.array(z.string()),
  uninformativeCount: z.number(),
  symbols: z.array(symbolCandidateSchema),
  commentTargets: z.array(memberSummaryTargetSchema),
  neighbors: z.array(neighborTypeInfoSchema),
  incomingNeighbors: z.array(incomingNeighborInfoSchema),
});

const appliedRenameInfoSchema = z.object({
  containingTypeFullName: z.string(),
  methodName: z.string(),
  parameterTypes: z.array(z.string()),
  kind: z.string(),
  oldName: z.string(),
  newName: z.string(),
  declarationLine: z.number(),
  tokenCount: z.number(),
  parameterOrdinal: z.number().nullable(),
});

const ilDiffEntrySchema = z.object({
  typeName: z.string(),
  memberName: z.string().nullable(),
  category: z.string(),
  instructionIndex: z.number().nullable(),
  before: z.string(),
  after: z.string(),
});

const applyResultSchema = z.object({
  passed: z.boolean(),
  targetFile: z.string(),
  outputFile: z.string().nullable(),
  appliedRenames: z.array(appliedRenameInfoSchema),
  appliedComments: z.number(),
  validationErrors: z.array(z.string()),
  compileErrors: z.array(z.string()),
  ilDiffs: z.array(ilDiffEntrySchema),
  checkedTypes: z.number(),
  checkedMethods: z.number(),
  checkedInstructions: z.number(),
  elapsedMs: z.number(),
});

export type ScanFileEntry = z.infer<typeof scanFileEntrySchema>;
export type ScanResult = z.infer<typeof scanResultSchema>;
export type SymbolCandidate = z.infer<typeof symbolCandidateSchema>;
export type NeighborTypeInfo = z.infer<typeof neighborTypeInfoSchema>;
export type IncomingNeighborInfo = z.infer<typeof incomingNeighborInfoSchema>;
export type MemberSummaryTarget = z.infer<typeof memberSummaryTargetSchema>;
export type InspectResult = z.infer<typeof inspectResultSchema>;
export type AppliedRenameInfo = z.infer<typeof appliedRenameInfoSchema>;
export type IlDiffEntry = z.infer<typeof ilDiffEntrySchema>;
export type ApplyResult = z.infer<typeof applyResultSchema>;

export async function scanProject(
  sfmToolsDll: string,
  projectPath: string,
  top = 0,
  signal?: AbortSignal,
  renameObfuscatedPrivateMembers = false,
): Promise<ScanResult> {
  const args = ["polish", "scan", "--project", projectPath, "--top", String(top)];
  if (renameObfuscatedPrivateMembers) args.push("--rename-obfuscated-private-members");
  const { data } = await runSfmToolsJson({
    dll: sfmToolsDll,
    args,
    schema: scanResultSchema,
    allowedExitCodes: [0],
    signal,
    label: "Sfm.Tools polish scan",
  });
  return data;
}

export async function inspectTarget(
  sfmToolsDll: string,
  projectPath: string,
  targetPath: string,
  maxIncoming = 20,
  signal?: AbortSignal,
  renameObfuscatedPrivateMembers = false,
): Promise<InspectResult> {
  const args = [
    "polish",
    "inspect",
    "--project",
    projectPath,
    "--target",
    targetPath,
    "--max-incoming",
    String(maxIncoming),
  ];
  if (renameObfuscatedPrivateMembers) args.push("--rename-obfuscated-private-members");
  const { data } = await runSfmToolsJson({
    dll: sfmToolsDll,
    args,
    schema: inspectResultSchema,
    allowedExitCodes: [0],
    signal,
    label: "Sfm.Tools polish inspect",
  });
  return data;
}

export async function applyAndVerifyPlan(options: {
  sfmToolsDll: string;
  projectPath: string;
  targetPath: string;
  planPath: string;
  outputPath?: string;
  forbidNonPrivateParams?: boolean;
  renameObfuscatedPrivateMembers?: boolean;
  signal?: AbortSignal;
}): Promise<ApplyResult> {
  const args = [
    "polish",
    "apply",
    "--project",
    options.projectPath,
    "--target",
    options.targetPath,
    "--plan",
    options.planPath,
  ];
  if (options.outputPath) args.push("--output", options.outputPath);
  if (options.forbidNonPrivateParams) args.push("--forbid-non-private-params");
  if (options.renameObfuscatedPrivateMembers) args.push("--rename-obfuscated-private-members");

  const { data, success } = await runSfmToolsJson({
    dll: options.sfmToolsDll,
    args,
    schema: applyResultSchema,
    allowedExitCodes: [0, 1],
    signal: options.signal,
    label: "Sfm.Tools polish apply",
  });
  if (data.passed !== success) {
    throw new Error("Sfm.Tools polish apply report and exit status disagree");
  }
  return data;
}

export function formatApplyReport(result: ApplyResult): string {
  const lines: string[] = [];
  if (result.passed) {
    lines.push("STATUS: PASS");
    lines.push(
      `Applied ${result.appliedRenames.length} rename(s) and ${result.appliedComments} comment(s).`,
    );
    if (result.checkedInstructions > 0) {
      lines.push(
        `Verified whole-assembly IL equivalence: ${result.checkedTypes} types, ` +
          `${result.checkedMethods} methods, ${result.checkedInstructions} IL instructions, 0 diffs (${result.elapsedMs} ms).`,
      );
    } else {
      lines.push(`Empty plan verified with 0 changes (${result.elapsedMs} ms).`);
    }
    return lines.join("\n");
  }

  lines.push("STATUS: FAIL");
  if (result.validationErrors.length > 0) {
    lines.push("Validation errors:");
    for (const err of result.validationErrors) lines.push(`- ${err}`);
  }
  if (result.compileErrors.length > 0) {
    lines.push("Compile errors:");
    for (const err of result.compileErrors.slice(0, 20)) lines.push(`- ${err}`);
  }
  if (result.ilDiffs.length > 0) {
    lines.push(`IL diffs (${result.ilDiffs.length} shown):`);
    for (const diff of result.ilDiffs.slice(0, 20)) {
      const loc = diff.instructionIndex !== null ? `#${diff.instructionIndex}` : "";
      lines.push(
        `- [${diff.category}] ${diff.typeName}::${diff.memberName ?? ""}${loc} ` +
          `before='${diff.before}' after='${diff.after}'`,
      );
    }
  }
  return lines.join("\n");
}
