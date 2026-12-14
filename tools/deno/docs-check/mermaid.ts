import { parseHTML } from "linkedom";
import { memoizeAsync } from "../lib/cache.ts";

interface MermaidApi {
  initialize(config: Record<string, unknown>): void;
  parse(text: string): Promise<unknown>;
}

const getMermaid = memoizeAsync(
  async (): Promise<MermaidApi> => {
    const dom = parseHTML("<!doctype html><html><body></body></html>") as unknown as {
      window: { DOMParser: unknown };
      document: unknown;
    };
    const globals = globalThis as Record<string, unknown>;
    if (!globals.window) globals.window = dom.window;
    if (!globals.document) globals.document = dom.document;
    if (!globals.DOMParser) globals.DOMParser = dom.window.DOMParser;

    const mod = await import("mermaid") as { default: MermaidApi };
    mod.default.initialize({ startOnLoad: false });
    return mod.default;
  },
  () => "mermaid",
);

export async function validateMermaidDiagram(source: string): Promise<string | null> {
  const trimmed = source.trim();
  if (!trimmed) {
    return "Mermaid diagram block is empty";
  }
  const mermaid = await getMermaid();
  try {
    await mermaid.parse(trimmed);
    return null;
  } catch (error) {
    const raw = error instanceof Error ? error.message : String(error);
    return raw
      .split(/\r?\n/)
      .map((line) => line.trimEnd())
      .filter((line) => line.length > 0)
      .slice(0, 4)
      .join(" | ");
  }
}
