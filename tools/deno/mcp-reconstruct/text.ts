export function formatLines(text: string, start: number, limit: number): string {
  const lines = text.split("\n");
  const from = Math.min(Math.max(1, start), lines.length) - 1;
  const to = Math.min(from + limit, lines.length);
  return `Lines ${from + 1}-${to} of ${lines.length}:\n` +
    lines.slice(from, to).map((line, i) => `${from + i + 1}: ${line}`).join("\n");
}
