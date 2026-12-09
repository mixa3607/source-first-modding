import { z } from "zod";
import { memoizeAsync } from "../lib/cache.ts";
import { readFileWithin } from "../lib/paths.ts";
import type { IdaSession, NativeFieldAccess, NativeFloatConst } from "./ida.ts";
import { splitFullType } from "./il2cpp.ts";

const reportSchema = z.object({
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

export type CheckReport = z.infer<typeof reportSchema>;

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

export function createChecker(
  checkerDll: string,
  repoRoot: string,
  workspaceRoot: string,
  workDir: string,
  ida: IdaSession,
  resolveStringLiteral: (id: number) => string | undefined,
  assembly = "Assembly-CSharp",
) {
  const decoder = new TextDecoder();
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
    const baseName = splitFullType(fullType).name.replace(/<.*$/, "");
    const rows = await ida.collectFacts(addresses);
    return {
      schemaVersion: 2,
      fullType,
      methods: rows.map(({ stringIds, missing, ...method }) => ({
        ...method,
        strings: resolveStrings(stringIds),
        exclusion: missing
          ? "no-ida-function"
          : method.size <= sharedFunctionMaxSize && !method.name.includes(baseName)
          ? "shared-small-function"
          : null,
      })),
    };
  }, (fullType, addresses) => `${fullType}:${addresses.join(",")}`);

  async function runCheckProcess(
    snapshot: string,
    fullType: string,
    factsPath: string,
    extraFactsPath: string | undefined,
    signal?: AbortSignal,
  ): Promise<CheckReport> {
    const timeout = AbortSignal.timeout(checkerTimeout);
    const commandSignal = signal ? AbortSignal.any([signal, timeout]) : timeout;
    const args = [
      checkerDll,
      "reconstruct",
      "check",
      "--file",
      snapshot,
      "--type",
      fullType,
      "--assembly",
      assembly,
      "--native-facts",
      factsPath,
      "--repo-root",
      repoRoot,
    ];
    if (extraFactsPath) args.push("--extra-facts", extraFactsPath);
    const result = await new Deno.Command("dotnet", {
      args,
      cwd: repoRoot,
      stdout: "piped",
      stderr: "piped",
      signal: commandSignal,
    }).output();
    if (result.code !== 0 && result.code !== 1) {
      throw new Error(`Reconstruction check could not complete: ${decoder.decode(result.stderr).trim()}`);
    }
    const report = reportSchema.parse(JSON.parse(decoder.decode(result.stdout)));
    if (report.passed !== result.success) throw new Error("Checker report and exit status disagree");
    return report;
  }

  return function prepareCheck(fullType: string, addresses: number[], sourcePath: string, factsPath: string) {
    const writeFacts = memoizeAsync(async () => {
      const facts = await factsFor(fullType, addresses);
      const pendingPath = `${factsPath}.${crypto.randomUUID()}.tmp`;
      try {
        await Deno.writeTextFile(pendingPath, JSON.stringify(facts, null, 2) + "\n", { mode: 0o600 });
        await Deno.rename(pendingPath, factsPath);
      } catch (error) {
        await removeIfExists(pendingPath);
        throw error;
      }
    }, () => factsPath);

    return async function check(signal?: AbortSignal): Promise<CheckReport> {
      const source = await readFileWithin(workspaceRoot, sourcePath);
      await writeFacts();
      const snapshot = await Deno.makeTempFile({ dir: workDir, suffix: ".cs" });
      let extraFactsFile: string | undefined;
      try {
        await Deno.writeTextFile(snapshot, source);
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
        await removeIfExists(snapshot);
        if (extraFactsFile) await removeIfExists(extraFactsFile);
      }
    };
  };
}

async function removeIfExists(path: string): Promise<void> {
  try {
    await Deno.remove(path);
  } catch (error) {
    if (!(error instanceof Deno.errors.NotFound)) throw error;
  }
}
