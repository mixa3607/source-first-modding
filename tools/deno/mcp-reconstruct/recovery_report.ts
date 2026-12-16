export interface RecoveryIssue {
  code: string;
  message?: string;
}

export interface RecoveryFlaggedMethod {
  assembly?: string;
  type?: string;
  method?: string;
  rva?: string;
  status?: string;
  hasNativeEhHandler?: boolean;
  issues?: RecoveryIssue[];
}

interface RecoveryReportDocument {
  flaggedMethods?: RecoveryFlaggedMethod[];
}

export interface RecoveryReportIndex {
  summarizeType(fullType: string): string[];
}

const maxMethodsPerType = 60;

function stripGenericSuffix(name: string): string {
  return name.replace(/<[^>]*>/g, "").replace(/`\d+/g, "");
}

function normalizeLookupKey(typeName: string): string {
  const topLevel = typeName.split(/[+/]/, 1)[0] ?? typeName;
  return stripGenericSuffix(topLevel).trim();
}

function formatMethodLabel(entry: RecoveryFlaggedMethod, topLevelKey: string): string {
  const rawType = entry.type ?? "";
  const method = entry.method ?? "(unknown)";
  const rva = entry.rva ? ` [${entry.rva}]` : "";
  const sepIdx = rawType.search(/[+/]/);
  if (sepIdx >= 0) {
    const nested = rawType.slice(sepIdx + 1).replace(/[+/]/g, ".");
    return `${nested}.${method}${rva}`;
  }
  const cleanType = normalizeLookupKey(rawType);
  return cleanType === topLevelKey ? `${method}${rva}` : `${rawType}.${method}${rva}`;
}

function issuePriority(code: string): number {
  if (code === "NativeExceptionHandler") return 0;
  if (code === "CoalescedMultiFieldStore") return 1;
  if (code === "SharedGenericLeak") return 2;
  if (code.startsWith("Invalid")) return 3;
  if (code.startsWith("NotImplemented:")) return 4;
  if (code === "UnresolvedNewArr" || code === "IndirectCall" || code === "UnknownCallTarget") return 5;
  if (code === "UnmanagedMemoryLoad" || code === "UnmanagedMemoryStore") return 6;
  if (code === "MethodNotFound") return 7;
  if (code === "UninitializedLocalRead") return 8;
  return 9;
}

function summarizeIssues(entry: RecoveryFlaggedMethod): { summary: string; bestPriority: number } {
  const counts = new Map<string, number>();
  for (const issue of entry.issues ?? []) {
    if (!issue?.code) continue;
    counts.set(issue.code, (counts.get(issue.code) ?? 0) + 1);
  }
  if (entry.hasNativeEhHandler && !counts.has("NativeExceptionHandler")) {
    counts.set("NativeExceptionHandler", 1);
  }
  if (counts.size === 0 && entry.status && entry.status !== "ok") {
    counts.set(`Status:${entry.status}`, 1);
  }

  const ordered = [...counts.entries()].sort((a, b) =>
    issuePriority(a[0]) - issuePriority(b[0]) || a[0].localeCompare(b[0])
  );
  const bestPriority = ordered.length > 0 ? issuePriority(ordered[0][0]) : 99;
  const summary = ordered.map(([code, count]) => count > 1 ? `${code}×${count}` : code).join(", ");
  return { summary, bestPriority };
}

/**
 * Load Cpp2IL's `recovery-report.json` and index flagged methods for `assembly`
 * by enclosing top-level type (rolling nested `Outer+<Run>d__1` entries up to `Outer`).
 * Returns `null` when the file does not exist so older extractions continue to work.
 */
export function loadRecoveryReport(reportPath: string | null, assembly: string): RecoveryReportIndex | null {
  if (!reportPath) return null;
  let raw: string;
  try {
    raw = Deno.readTextFileSync(reportPath);
  } catch (error) {
    if (error instanceof Deno.errors.NotFound) return null;
    throw error;
  }

  const doc = JSON.parse(raw) as RecoveryReportDocument;
  const targetDll = assembly.endsWith(".dll") ? assembly : `${assembly}.dll`;
  const targetBare = assembly.endsWith(".dll") ? assembly.slice(0, -4) : assembly;
  const byType = new Map<string, Array<{ label: string; summary: string; priority: number }>>();

  for (const entry of doc.flaggedMethods ?? []) {
    if (entry.assembly !== targetDll && entry.assembly !== targetBare) continue;
    if (!entry.type) continue;
    const key = normalizeLookupKey(entry.type);
    const { summary, bestPriority } = summarizeIssues(entry);
    if (!summary) continue;
    const label = formatMethodLabel(entry, key);
    let list = byType.get(key);
    if (!list) {
      list = [];
      byType.set(key, list);
    }
    list.push({ label, summary, priority: bestPriority });
  }

  for (const list of byType.values()) {
    list.sort((a, b) => a.priority - b.priority || a.label.localeCompare(b.label));
  }

  return {
    summarizeType(fullType: string): string[] {
      const key = normalizeLookupKey(fullType);
      const list = byType.get(key);
      if (!list || list.length === 0) return [];

      const lines = [
        "\n## Cpp2IL recovery diagnostics",
        "Methods flagged by Cpp2IL (inspect via `get_native` even if the C# body looks clean):",
      ];
      const shown = list.slice(0, maxMethodsPerType);
      for (const item of shown) {
        lines.push(`- ${item.label}: ${item.summary}`);
      }
      if (list.length > shown.length) {
        lines.push(`- ... and ${list.length - shown.length} more flagged method(s)`);
      }
      return lines;
    },
  };
}
