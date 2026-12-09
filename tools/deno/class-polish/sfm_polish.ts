export interface ScanFileEntry {
  relativePath: string;
  absolutePath: string;
  primaryType: string;
  isOverride: boolean;
  lineCount: number;
  uninformativeLocals: number;
  uninformativeParameters: number;
  totalUninformative: number;
  sampleCounts: Record<string, number>;
}

export interface ScanResult {
  totalFiles: number;
  overrideFiles: number;
  filesWithUninformative: number;
  entries: ScanFileEntry[];
}

export interface SymbolCandidate {
  type: string;
  method: string;
  parameterTypes: string[];
  kind: string;
  name: string;
  symbolType: string;
  line: number;
  isUninformative: boolean;
  renameAllowed: boolean;
  disallowReason: string | null;
}

export interface NeighborTypeInfo {
  fullType: string;
  relativePath: string;
  absolutePath: string;
}

export interface IncomingNeighborInfo {
  fullType: string;
  relativePath: string;
  absolutePath: string;
  referenceCount: number;
}

export interface MemberSummaryTarget {
  target: string;
  type: string;
  name: string;
  parameterTypes: string[] | null;
  line: number;
  hasDocComment: boolean;
}

export interface InspectResult {
  targetFile: string;
  relativePath: string;
  types: string[];
  uninformativeCount: number;
  symbols: SymbolCandidate[];
  commentTargets: MemberSummaryTarget[];
  neighbors: NeighborTypeInfo[];
  incomingNeighbors: IncomingNeighborInfo[];
}

export interface AppliedRenameInfo {
  containingTypeFullName: string;
  methodName: string;
  parameterTypes: string[];
  kind: string;
  oldName: string;
  newName: string;
  declarationLine: number;
  tokenCount: number;
  parameterOrdinal: number | null;
}

export interface IlDiffEntry {
  typeName: string;
  memberName: string | null;
  category: string;
  instructionIndex: number | null;
  before: string;
  after: string;
}

export interface ApplyResult {
  passed: boolean;
  targetFile: string;
  outputFile: string | null;
  appliedRenames: AppliedRenameInfo[];
  appliedComments: number;
  validationErrors: string[];
  compileErrors: string[];
  ilDiffs: IlDiffEntry[];
  checkedTypes: number;
  checkedMethods: number;
  checkedInstructions: number;
  elapsedMs: number;
}

async function runDotnetJson<T>(
  sfmToolsDll: string,
  args: string[],
  allowedExitCodes: number[],
  signal?: AbortSignal,
): Promise<{ exitCode: number; data: T }> {
  const cmd = new Deno.Command("dotnet", {
    args: [sfmToolsDll, ...args],
    stdin: "null",
    stdout: "piped",
    stderr: "piped",
    signal,
  });
  const output = await cmd.output();
  const stdout = new TextDecoder().decode(output.stdout);
  const stderr = new TextDecoder().decode(output.stderr);

  if (!allowedExitCodes.includes(output.code)) {
    throw new Error(
      `Sfm.Tools polish exited with ${output.code}: ${stderr.trim() || stdout.trim() || "(no output)"}`,
    );
  }
  try {
    return { exitCode: output.code, data: JSON.parse(stdout) as T };
  } catch (error) {
    throw new Error(`Failed to parse Sfm.Tools JSON (${String(error)}): ${stdout.slice(0, 500)}`);
  }
}

export async function scanProject(
  sfmToolsDll: string,
  projectPath: string,
  top = 0,
  signal?: AbortSignal,
): Promise<ScanResult> {
  const { data } = await runDotnetJson<ScanResult>(
    sfmToolsDll,
    ["polish", "scan", "--project", projectPath, "--top", String(top)],
    [0],
    signal,
  );
  return data;
}

export async function inspectTarget(
  sfmToolsDll: string,
  projectPath: string,
  targetPath: string,
  maxIncoming = 20,
  signal?: AbortSignal,
): Promise<InspectResult> {
  const { data } = await runDotnetJson<InspectResult>(
    sfmToolsDll,
    [
      "polish",
      "inspect",
      "--project",
      projectPath,
      "--target",
      targetPath,
      "--max-incoming",
      String(maxIncoming),
    ],
    [0],
    signal,
  );
  return data;
}

export async function applyAndVerifyPlan(options: {
  sfmToolsDll: string;
  projectPath: string;
  targetPath: string;
  planPath: string;
  outputPath?: string;
  forbidNonPrivateParams?: boolean;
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

  const { data } = await runDotnetJson<ApplyResult>(options.sfmToolsDll, args, [0, 1], options.signal);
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
