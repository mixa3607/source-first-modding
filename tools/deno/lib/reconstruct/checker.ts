import { z } from "zod";
import { memoizeAsync } from "../cache.ts";
import { readFileWithin, removeIfExists, writeTextAtomic } from "../paths.ts";
import { runSfmToolsJson } from "../sfm_tools.ts";
import type { IdaSession, NativeFieldAccess, NativeFloatConst } from "./ida.ts";
import { splitFullType } from "./metadata_index.ts";
import { stripGenericArguments } from "./types.ts";

export const checkReportSchema = z.object({
  passed: z.boolean(),
  artifacts: z.array(z.looseObject({ line: z.number(), rule: z.string(), message: z.string() })),
  compileErrors: z.array(z.string()),
  contractMismatches: z.array(z.string()),
  semanticMismatches: z.array(z.string()),
  semanticWarnings: z.array(z.string()).default([]),
  nativeCoverage: z.looseObject({ checkedMethods: z.number(), expectedMethods: z.number() }),
  requestedExtraFacts: z.array(z.number()).optional(),
});
const sharedFunctionMaxSize = 32;
const checkerTimeout = 120_000;

export type CheckReport = z.infer<typeof checkReportSchema>;

type ExtraFactMethod = {
  address: number;
  name: string;
  size: number;
  callees: string[];
  strings: string[];
  arg0Type: string;
  fieldAccesses: NativeFieldAccess[];
  floatConstants: NativeFloatConst[];
  catchCount: number;
};

export async function runCandidateCheckProcess(options: {
  repoRoot: string;
  snapshot: string;
  fullType: string;
  assembly: string;
  extraArgs: string[];
  label: string;
  signal?: AbortSignal;
}): Promise<CheckReport> {
  const { data: report, success } = await runSfmToolsJson({
    repoRoot: options.repoRoot,
    args: [
      "reconstruct",
      "check",
      "--file",
      options.snapshot,
      "--type",
      options.fullType,
      "--assembly",
      options.assembly,
      ...options.extraArgs,
      "--repo-root",
      options.repoRoot,
    ],
    schema: checkReportSchema,
    allowedExitCodes: [0, 1],
    cwd: options.repoRoot,
    timeoutMs: checkerTimeout,
    signal: options.signal,
    label: options.label,
  });
  if (report.passed !== success) throw new Error("Checker report and exit status disagree");
  return report;
}

export async function withCandidateSnapshot<T>(
  workspaceRoot: string,
  sourcePath: string,
  workDir: string,
  run: (snapshotPath: string) => Promise<T>,
): Promise<T> {
  const source = await readFileWithin(workspaceRoot, sourcePath);
  const snapshot = await Deno.makeTempFile({ dir: workDir, suffix: ".cs" });
  try {
    await Deno.writeTextFile(snapshot, source);
    return await run(snapshot);
  } finally {
    await removeIfExists(snapshot);
  }
}

export function createChecker(
  repoRoot: string,
  workspaceRoot: string,
  workDir: string,
  ida: IdaSession,
  resolveStringLiteral: (id: number) => string | undefined,
  assembly = "Assembly-CSharp",
  isSharedOutsideType?: (fullType: string, address: number) => boolean,
) {
  const extraFactsCache = new Map<number, Promise<ExtraFactMethod>>();

  function resolveStrings(stringIds: number[]): string[] {
    return stringIds.map((id) => {
      const value = resolveStringLiteral(id);
      if (value === undefined) throw new Error(`IDA refers to unknown StringLiteral_${id}`);
      return value;
    });
  }

  async function collectExtraFacts(addresses: number[]): Promise<ExtraFactMethod[]> {
    const unique = [...new Set(addresses)];
    const uncached = unique.filter((address) => !extraFactsCache.has(address));
    if (uncached.length > 0) {
      const batchPromise = ida.collectFacts(uncached).then((rows) => {
        const byAddress = new Map<number, ExtraFactMethod>();
        for (const { stringIds, missing: _missing, ...method } of rows) {
          byAddress.set(method.address, { ...method, strings: resolveStrings(stringIds) });
        }
        return byAddress;
      });
      for (const address of uncached) {
        const entry = batchPromise.then((byAddress) => {
          const found = byAddress.get(address);
          if (!found) throw new Error(`IDA did not return facts for 0x${address.toString(16)}`);
          return found;
        });
        entry.catch(() => {
          if (extraFactsCache.get(address) === entry) extraFactsCache.delete(address);
        });
        extraFactsCache.set(address, entry);
      }
    }
    return await Promise.all(unique.map((address) => extraFactsCache.get(address)!));
  }

  const factsFor = memoizeAsync(async (fullType: string, addresses: number[]) => {
    const baseName = stripGenericArguments(splitFullType(fullType).name);
    const rows = await ida.collectFacts(addresses);
    return {
      schemaVersion: 2,
      fullType,
      methods: rows.map(({ stringIds, missing, ...method }) => ({
        ...method,
        strings: resolveStrings(stringIds),
        exclusion: missing ? "no-ida-function" : method.size <= sharedFunctionMaxSize &&
            (isSharedOutsideType ? isSharedOutsideType(fullType, method.address) : !method.name.includes(baseName))
          ? "shared-small-function"
          : null,
      })),
    };
  }, (fullType, addresses) => `${fullType}:${addresses.join(",")}`);

  function runCheckProcess(
    snapshot: string,
    fullType: string,
    factsPath: string,
    extraFactsPath: string | undefined,
    signal?: AbortSignal,
  ): Promise<CheckReport> {
    const extraArgs = ["--native-facts", factsPath];
    if (extraFactsPath) extraArgs.push("--extra-facts", extraFactsPath);
    return runCandidateCheckProcess({
      repoRoot,
      snapshot,
      fullType,
      assembly,
      extraArgs,
      label: "Reconstruction check",
      signal,
    });
  }

  return function prepareCheck(fullType: string, addresses: number[], sourcePath: string, factsPath: string) {
    const writeFacts = memoizeAsync(async () => {
      const facts = await factsFor(fullType, addresses);
      await writeTextAtomic(factsPath, JSON.stringify(facts, null, 2) + "\n", { mode: 0o600 });
    }, () => factsPath);

    return function check(signal?: AbortSignal): Promise<CheckReport> {
      return withCandidateSnapshot(workspaceRoot, sourcePath, workDir, async (snapshot) => {
        await writeFacts();
        let extraFactsFile: string | undefined;
        try {
          const firstPass = await runCheckProcess(snapshot, fullType, factsPath, undefined, signal);
          if (firstPass.passed || !firstPass.requestedExtraFacts?.length) {
            return firstPass;
          }
          const extraMethods = await collectExtraFacts(firstPass.requestedExtraFacts);
          extraFactsFile = await Deno.makeTempFile({ dir: workDir, suffix: ".extra-facts.json" });
          await Deno.writeTextFile(
            extraFactsFile,
            JSON.stringify({ schemaVersion: 2, methods: extraMethods }, null, 2) + "\n",
            { mode: 0o600 },
          );
          return await runCheckProcess(snapshot, fullType, factsPath, extraFactsFile, signal);
        } finally {
          if (extraFactsFile) await removeIfExists(extraFactsFile);
        }
      });
    };
  };
}
