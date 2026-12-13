import type { z } from "zod";
import type { ScriptingBackend } from "../lib/config.ts";
import type { CheckReport } from "./checker.ts";
import type { lookupKind } from "./evidence.ts";

export interface NativeQuery {
  targets: string[];
  mode: "pseudocode" | "disasm" | "both";
  raw: boolean;
  instructionOffset: number;
  instructionLimit: number;
}

export interface ReconstructionEvidence extends Disposable {
  readonly sourceRoot: string;
  summarize(fullType: string): string[];
  lookup(kind: z.infer<typeof lookupKind>, queries: string[]): Promise<string>;
}

export interface ReconstructionBackend extends AsyncDisposable {
  readonly kind: ScriptingBackend;
  readonly evidence: ReconstructionEvidence;
  validateTask(fullType: string): void;
  inspectMethod(fullType: string, query: NativeQuery): Promise<string>;
  prepareCheck(
    fullType: string,
    sourcePath: string,
    factsPath: string,
  ): (signal?: AbortSignal) => Promise<CheckReport>;
}

export function splitLookupQuery(kind: z.infer<typeof lookupKind>, query: string): string[] {
  switch (kind) {
    case "type":
    case "field":
      return query.includes("<") ? [query] : query.split(/[,;|]/);
    case "cs":
      return [query];
    default:
      return query.split(/[;|]/);
  }
}
