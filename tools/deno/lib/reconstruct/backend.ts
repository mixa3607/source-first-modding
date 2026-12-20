import type { Logger } from "@std/log";
import { z } from "zod";
import type { ScriptingBackend } from "../config.ts";
import type { CheckReport } from "./checker.ts";
import { splitTopLevel } from "./types.ts";

export const lookupKind = z.enum(["enum", "type", "field", "cs", "string", "asset"]);
export type LookupKind = z.infer<typeof lookupKind>;

export type ReconstructLogger = Pick<Logger, "info" | "warn">;

export interface NativeQuery {
  targets: string[];
  mode?: "pseudocode" | "disasm" | "both";
  raw: boolean;
  instructionOffset: number;
  instructionLimit: number;
}

export interface ReconstructionEvidence extends Disposable {
  readonly sourceRoot: string;
  summarize(fullType: string): string[];
  lookup(kind: LookupKind, queries: string[]): Promise<string>;
}

export interface ReconstructionBackend extends AsyncDisposable {
  readonly kind: ScriptingBackend;
  readonly evidence: ReconstructionEvidence;
  validateTask(fullType: string): void;
  inspectMethod(fullType: string, query: NativeQuery): Promise<string>;
  prepareCheck(
    fullType: string,
    sourcePath: string,
    factsPath: string | null,
  ): (signal?: AbortSignal) => Promise<CheckReport>;
}

export function splitLookupQuery(kind: LookupKind, query: string): string[] {
  switch (kind) {
    case "type":
    case "field":
      return splitTopLevel(query, ",;|");
    case "cs":
      return [query];
    case "enum":
    case "string":
    case "asset":
      return query.split(/[;|]/);
  }
}
