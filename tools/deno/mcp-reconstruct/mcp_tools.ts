import { McpServer } from "@modelcontextprotocol/sdk/server/mcp.js";
import { z } from "zod";
import { readFileWithin } from "../lib/paths.ts";
import type { ReconstructionBackend } from "./backend.ts";
import type { CheckReport } from "./checker.ts";
import { lookupKind } from "./evidence.ts";
import { formatLines } from "./text.ts";

const pageInput = z.object({ page: z.number().int().min(1).default(1) });
const lookupInput = pageInput.extend({
  kind: lookupKind,
  queries: z.array(z.string().trim().min(1).max(512)).min(1).max(12),
});
const nativeInput = pageInput.extend({
  targets: z.array(z.string().trim().min(1).max(512)).min(1).max(10),
  mode: z.enum(["pseudocode", "disasm", "both"]).default("pseudocode"),
  raw: z.boolean().default(false),
  instructionOffset: z.number().int().min(0).max(1_000_000).default(0),
  instructionLimit: z.number().int().min(20).max(600).default(180),
});
const noteCategory = z.enum(["checker-bug", "mcp-bug", "workaround", "ambiguity"]);
const noteInput = z.object({
  category: noteCategory,
  message: z.string().trim().min(1).max(4_000),
});
const pageSize = 48_000;

export type NoteCategory = z.infer<typeof noteCategory>;

export interface TaskNote {
  timestamp: string;
  category: NoteCategory;
  message: string;
}

export interface StallCheckStatus {
  stalled: boolean;
  warning: boolean;
  stalledCount: number;
  bestIssueCount: number;
  issueCount: number;
}

export interface StallTracker {
  record(report: CheckReport): StallCheckStatus;
}

export function countCheckIssues(report: CheckReport): number {
  return report.artifacts.length +
    report.compileErrors.length +
    report.contractMismatches.length +
    report.semanticMismatches.length;
}

export function createStallTracker(maxStalledChecks: number): StallTracker {
  let bestIssueCount = Number.POSITIVE_INFINITY;
  let stalledCount = 0;

  return {
    record(report: CheckReport): StallCheckStatus {
      if (report.passed) {
        bestIssueCount = 0;
        stalledCount = 0;
        return { stalled: false, warning: false, stalledCount: 0, bestIssueCount: 0, issueCount: 0 };
      }

      const issueCount = countCheckIssues(report);
      if (issueCount < bestIssueCount) {
        bestIssueCount = issueCount;
        stalledCount = 0;
        return { stalled: false, warning: false, stalledCount: 0, bestIssueCount, issueCount };
      }

      stalledCount++;
      if (maxStalledChecks <= 0) {
        return { stalled: false, warning: false, stalledCount, bestIssueCount, issueCount };
      }

      const stalled = stalledCount >= maxStalledChecks;
      const warning = !stalled && maxStalledChecks >= 2 && stalledCount === maxStalledChecks - 1;
      return { stalled, warning, stalledCount, bestIssueCount, issueCount };
    },
  };
}

export interface Candidate {
  fullType: string;
  workspaceRoot: string;
  sourcePath: string;
  toolPrefix?: string;
  check: () => Promise<CheckReport>;
  recordNote: (note: TaskNote) => Promise<void>;
  stallTracker?: StallTracker;
  onStall?: (reason: string) => void;
}

export function createCandidateMcp(
  candidateOrGetter: Candidate | (() => Candidate),
  backend: ReconstructionBackend,
): McpServer {
  const resolveCandidate = typeof candidateOrGetter === "function" ? candidateOrGetter : () => candidateOrGetter;
  const { evidence } = backend;
  const isMono = backend.kind === "mono";
  const server = new McpServer({ name: "reconstruct", version: "1" });

  server.registerTool("get_task_context", {
    description: isMono
      ? "Read the candidate overview, Mono metadata members and Unity prefab/scene bindings."
      : "Read the candidate overview, IL2CPP members and Unity prefab/scene bindings.",
    inputSchema: pageInput.shape,
  }, ({ page }: z.infer<typeof pageInput>) =>
    runTool("get_task_context", async () => {
      const { fullType, workspaceRoot, sourcePath } = resolveCandidate();
      const source = await readFileWithin(workspaceRoot, sourcePath);
      return textResult(
        [
          `# ${fullType}`,
          `Editable file: ${sourcePath}`,
          `Read-only recovered C# reference: ${evidence.sourceRoot}`,
          ...evidence.summarize(fullType),
          "\n## Candidate excerpt",
          formatLines(source, 1, 100),
        ].join("\n"),
        page,
      );
    }));

  server.registerTool(
    "lookup",
    {
      description: "Search the read-only metadata, recovered C#, strings or Unity asset indexes.",
      inputSchema: lookupInput.shape,
    },
    ({ kind, queries, page }: z.infer<typeof lookupInput>) =>
      runTool("lookup", async () => {
        resolveCandidate();
        return textResult(await evidence.lookup(kind, queries), page);
      }),
  );

  server.registerTool(
    "get_native",
    {
      description: isMono
        ? "Inspect target or cross-class Mono CIL disassembly by method name, Type.Method, or token (0x06...). Use raw to disable proxy-call resolution."
        : "Inspect target or cross-class methods by name, RVA or VA. Use raw for unfiltered Hex-Rays.",
      inputSchema: nativeInput.shape,
    },
    (query: z.infer<typeof nativeInput>) =>
      runTool("get_native", async () => {
        const { fullType } = resolveCandidate();
        return textResult(await backend.inspectMethod(fullType, query), query.page);
      }),
  );

  server.registerTool("check_candidate", {
    description: isMono
      ? "Run the artifact, compilation, Mono metadata/attribute contract, and CIL semantic facts checks on this candidate."
      : "Run the artifact, compilation, IL2CPP contract and native facts checks on this candidate.",
  }, () =>
    runTool("check_candidate", async () => {
      const candidate = resolveCandidate();
      const { fullType, check } = candidate;
      const report = await check();
      let text = describeCheck(fullType, report, backend.kind);
      if (candidate.stallTracker) {
        const status = candidate.stallTracker.record(report);
        if (status.warning) {
          const noteTool = `${candidate.toolPrefix ?? "reconstruct"}_report_note`;
          text += `\n[STALL WARNING] ${status.stalledCount} consecutive check(s) without reducing issue count ` +
            `(best: ${status.bestIssueCount}). If blocked by a checker/MCP issue, call ${noteTool} ` +
            `and stop; the next non-improving check will abort this task.`;
        } else if (status.stalled) {
          const reason = `Aborted after ${status.stalledCount} consecutive non-improving check_candidate call(s) ` +
            `(best issue count: ${status.bestIssueCount})`;
          text += `\n[STALLED] ${reason}.`;
          if (candidate.onStall) {
            queueMicrotask(() => candidate.onStall?.(reason));
          }
        }
      }
      return {
        content: [{ type: "text" as const, text }],
        structuredContent: report,
      };
    }));

  server.registerTool("report_note", {
    description:
      "Record a diagnostic note about a suspected checker/MCP bug, forced workaround, or binary ambiguity. Does not replace passing check_candidate.",
    inputSchema: noteInput.shape,
  }, ({ category, message }: z.infer<typeof noteInput>) =>
    runTool("report_note", async () => {
      const candidate = resolveCandidate();
      await candidate.recordNote({ timestamp: new Date().toISOString(), category, message });
      return { content: [{ type: "text" as const, text: `Recorded ${category} note.` }] };
    }));

  return server;
}

function describeCheck(fullType: string, report: CheckReport, backendKind: "il2cpp" | "mono"): string {
  const { artifacts, compileErrors, contractMismatches, semanticMismatches, semanticWarnings, nativeCoverage } = report;
  const warnSummary = semanticWarnings.length > 0 ? `, ${semanticWarnings.length} warning` : "";
  const semanticTag = backendKind === "mono" ? "CIL" : "NATIVE";
  const semanticWord = backendKind === "mono" ? "cil" : "native";
  const coverageLine = backendKind === "mono"
    ? `CIL methods checked: ${nativeCoverage.checkedMethods}/${nativeCoverage.expectedMethods}.`
    : `Native method addresses checked: ${nativeCoverage.checkedMethods}/${nativeCoverage.expectedMethods}.`;
  return [
    `STATUS: ${report.passed ? "PASS" : "FAIL"} (${fullType})`,
    `Issues: ${artifacts.length} artifact, ${compileErrors.length} compile, ` +
    `${contractMismatches.length} contract, ${semanticMismatches.length} ${semanticWord}${warnSummary}.`,
    coverageLine,
    ...artifacts.slice(0, 30).map(({ line, rule, message }) => `[ARTIFACT] ${line} ${rule}: ${message}`),
    ...compileErrors.slice(0, 35).map((message) => `[COMPILE] ${message}`),
    ...contractMismatches.slice(0, 20).map((message) => `[CONTRACT] ${message}`),
    ...semanticMismatches.slice(0, 20).map((message) => `[${semanticTag}] ${message}`),
    ...semanticWarnings.slice(0, 15).map((message) => `[WARN] ${message}`),
  ].join("\n");
}

async function runTool<T>(
  name: string,
  fn: () => Promise<T>,
): Promise<T | { isError: true; content: [{ type: "text"; text: string }] }> {
  try {
    return await fn();
  } catch (error) {
    const message = error instanceof Error ? error.message : String(error);
    return {
      isError: true,
      content: [{ type: "text", text: `${name} failed: ${message}` }],
    };
  }
}

function textResult(text: string, page = 1): { content: [{ type: "text"; text: string }] } {
  const pages = Math.max(1, Math.ceil(text.length / pageSize));
  const chunk = page > pages
    ? `Page ${page} is outside 1–${pages}.`
    : text.slice((page - 1) * pageSize, page * pageSize);
  const notice = page < pages ? `\n\n[Page ${page}/${pages}; next page: ${page + 1}]` : "";
  return { content: [{ type: "text", text: chunk + notice }] };
}
