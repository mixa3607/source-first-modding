import { structuredPatch } from "diff";

function normalizeForDiff(text: string): string {
  const lines = text
    .split(/\r?\n/)
    .filter((line) => !line.startsWith("// ---- Created") && line.trim() !== "");
  return lines.length > 0 ? `${lines.join("\n")}\n` : "";
}

export function compactLineDiff(baseText: string, varText: string): string {
  const normalizedBase = normalizeForDiff(baseText);
  const normalizedVar = normalizeForDiff(varText);
  if (normalizedBase === normalizedVar) return "(identical to base)";

  const patch = structuredPatch("base", "variant", normalizedBase, normalizedVar, undefined, undefined, {
    context: 2,
  });
  if (patch.hunks.length === 0) return "(identical to base)";

  const out: string[] = [];
  for (let i = 0; i < patch.hunks.length; i++) {
    if (i > 0) out.push("@@ ... @@");
    for (const line of patch.hunks[i].lines) {
      if (line.startsWith("\\ No newline")) continue;
      out.push(`${line[0]} ${line.slice(1)}`);
    }
  }
  return out.join("\n");
}
