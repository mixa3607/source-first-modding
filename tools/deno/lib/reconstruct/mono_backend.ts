import { join } from "@std/path";
import { DatabaseSync } from "node:sqlite";
import { z } from "zod";
import { runSfmToolsJson } from "../sfm_tools.ts";
import type { NativeQuery, ReconstructionBackend, ReconstructLogger } from "./backend.ts";
import { type CheckReport, runCandidateCheckProcess, withCandidateSnapshot } from "./checker.ts";
import { createCSharpReference } from "./csharp.ts";
import { createEvidence } from "./evidence.ts";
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
  workspaceRoot: string;
  workDir: string;
  sourceRoot: string;
  managedDir: string;
  unityDatabase: string | null;
  logger?: ReconstructLogger;
}

export async function openMonoBackend(options: MonoBackendOptions): Promise<ReconstructionBackend> {
  await using startup = new AsyncDisposableStack();
  const managedDir = await Deno.realPath(options.managedDir);
  const sourceRoot = await Deno.realPath(options.sourceRoot);
  const indexPath = join(options.workDir, "mono-index.sqlite");

  options.logger?.info(`Indexing Mono metadata from ${managedDir} (${options.assembly}.dll)...`);
  const { data: indexSummary } = await runSfmToolsJson({
    repoRoot: options.repoRoot,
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
  options.logger?.info(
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

  const evidence = createEvidence({
    source,
    metadata,
    unity,
    missingUnityMessage: "Unity asset index is not configured for this Mono session.",
  });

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
      repoRoot: options.repoRoot,
      args,
      schema: monoIlReportSchema,
      cwd: options.repoRoot,
      timeoutMs: checkerTimeout,
      label: "Mono CIL inspection",
    });
    return data.text;
  }

  function prepareCheck(fullType: string, sourcePath: string, _factsPath: string) {
    return function check(signal?: AbortSignal): Promise<CheckReport> {
      return withCandidateSnapshot(
        options.workspaceRoot,
        sourcePath,
        options.workDir,
        (snapshot) =>
          runCandidateCheckProcess({
            repoRoot: options.repoRoot,
            snapshot,
            fullType,
            assembly: options.assembly,
            extraArgs: ["--backend", "mono", "--managed-dir", managedDir],
            label: "Mono reconstruction check",
            signal,
          }),
      );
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
