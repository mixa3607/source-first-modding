import { join } from "@std/path";
import { DatabaseSync } from "node:sqlite";
import { z } from "zod";
import { readFileWithin } from "../lib/paths.ts";
import { runSfmToolsJson } from "../lib/sfm_tools.ts";
import {
  type NativeQuery,
  type ReconstructionBackend,
  type ReconstructionEvidence,
  splitLookupQuery,
} from "./backend.ts";
import { type CheckReport, checkReportSchema } from "./checker.ts";
import { createCSharpReference } from "./csharp.ts";
import type { lookupKind } from "./evidence.ts";
import { createMonoIndex } from "./mono_index.ts";
import { createUnityIndex } from "./unity.ts";

const checkerTimeout = 120_000;
const indexBuildTimeout = 120_000;

const monoIndexSummarySchema = z.object({
  outputPath: z.string(),
  assembliesIndexed: z.number(),
  typesIndexed: z.number(),
  fieldsIndexed: z.number(),
  methodsIndexed: z.number(),
  stringsIndexed: z.number(),
});

const monoIlReportSchema = z.object({
  text: z.string(),
});

export interface MonoBackendOptions {
  repoRoot: string;
  assembly: string;
  checkerDll: string;
  workspaceRoot: string;
  workDir: string;
  sourceRoot: string;
  managedDir: string;
  unityDatabase: string | null;
  log?: (level: "info" | "warn", message: string) => void;
}

export async function openMonoBackend(options: MonoBackendOptions): Promise<ReconstructionBackend> {
  await using startup = new AsyncDisposableStack();
  const managedDir = await Deno.realPath(options.managedDir);
  const sourceRoot = await Deno.realPath(options.sourceRoot);
  const indexPath = join(options.workDir, "mono-index.sqlite");

  options.log?.("info", `Indexing Mono metadata from ${managedDir} (${options.assembly}.dll)...`);
  const { data: indexSummary } = await runSfmToolsJson({
    dll: options.checkerDll,
    args: [
      "reconstruct",
      "mono-index",
      "--managed-dir",
      managedDir,
      "--assembly",
      options.assembly,
      "--output",
      indexPath,
    ],
    schema: monoIndexSummarySchema,
    cwd: options.repoRoot,
    timeoutMs: indexBuildTimeout,
    label: "Mono metadata index build",
  });
  options.log?.(
    "info",
    `Indexed ${indexSummary.assembliesIndexed} Mono assemblies ` +
      `(${indexSummary.typesIndexed} types, ${indexSummary.methodsIndexed} methods, ${indexSummary.stringsIndexed} strings).`,
  );

  const monoDb = startup.use(new DatabaseSync(indexPath, { readOnly: true }));
  const assetsDb = options.unityDatabase
    ? startup.use(new DatabaseSync(options.unityDatabase, { readOnly: true }))
    : null;
  const source = createCSharpReference(sourceRoot);
  const metadata = createMonoIndex(monoDb, source, `${options.assembly}.dll`);
  const unity = assetsDb ? createUnityIndex(assetsDb) : null;

  const lookups = {
    enum: metadata.lookupEnum,
    type: metadata.lookupType,
    field: metadata.lookupField,
    cs: source.lookup,
    string: metadata.lookupString,
    asset: (query: string) =>
      unity ? unity.lookup(query) : "Unity asset index is not configured for this Mono session.",
  };

  const evidence: ReconstructionEvidence = {
    sourceRoot: source.root,
    summarize(fullType: string): string[] {
      return [
        ...metadata.summarizeType(fullType),
        ...(unity ? unity.summarizeBindings(fullType) : []),
      ];
    },
    async lookup(kind: z.infer<typeof lookupKind>, queries: string[]): Promise<string> {
      const expanded = queries
        .flatMap((query) => splitLookupQuery(kind, query))
        .map((query) => query.trim())
        .filter(Boolean);
      if (expanded.length === 0) return "ERROR: Provide a non-empty query or queries array.";

      const results: string[] = [];
      for (const query of expanded.slice(0, 12)) results.push(await lookups[kind](query));
      return results.join("\n\n");
    },
    [Symbol.dispose]() {
      // Owned by backend startup stack.
    },
  };

  async function inspectMethod(fullType: string, query: NativeQuery): Promise<string> {
    const args = [
      "reconstruct",
      "mono-il",
      "--managed-dir",
      managedDir,
      "--assembly",
      options.assembly,
      "--type",
      fullType,
      "--instruction-offset",
      String(query.instructionOffset),
      "--instruction-limit",
      String(query.instructionLimit),
    ];
    if (query.raw) args.push("--raw");
    for (const target of query.targets) {
      args.push("--target", target);
    }

    const { data } = await runSfmToolsJson({
      dll: options.checkerDll,
      args,
      schema: monoIlReportSchema,
      cwd: options.repoRoot,
      timeoutMs: checkerTimeout,
      label: "Mono CIL inspection",
    });
    return data.text;
  }

  function prepareCheck(fullType: string, sourcePath: string, _factsPath: string) {
    return async function check(signal?: AbortSignal): Promise<CheckReport> {
      const content = await readFileWithin(options.workspaceRoot, sourcePath);
      const snapshot = await Deno.makeTempFile({ dir: options.workDir, suffix: ".cs" });
      try {
        await Deno.writeTextFile(snapshot, content);
        const { data: report, success } = await runSfmToolsJson({
          dll: options.checkerDll,
          args: [
            "reconstruct",
            "check",
            "--file",
            snapshot,
            "--type",
            fullType,
            "--assembly",
            options.assembly,
            "--backend",
            "mono",
            "--managed-dir",
            managedDir,
            "--repo-root",
            options.repoRoot,
          ],
          schema: checkReportSchema,
          allowedExitCodes: [0, 1],
          cwd: options.repoRoot,
          timeoutMs: checkerTimeout,
          signal,
          label: "Mono reconstruction check",
        });
        if (report.passed !== success) throw new Error("Checker report and exit status disagree");
        return report;
      } finally {
        await removeIfExists(snapshot);
      }
    };
  }

  const resources = startup.move();
  return {
    kind: "mono",
    evidence,
    validateTask(fullType: string) {
      if (!metadata.hasType(fullType)) {
        throw new Error(`Type '${fullType}' was not found in Mono assembly '${options.assembly}.dll'`);
      }
    },
    inspectMethod,
    prepareCheck,
    async [Symbol.asyncDispose]() {
      await resources.disposeAsync();
    },
  };
}

async function removeIfExists(path: string): Promise<void> {
  try {
    await Deno.remove(path);
  } catch (error) {
    if (!(error instanceof Deno.errors.NotFound)) throw error;
  }
}
