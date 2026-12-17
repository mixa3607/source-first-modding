import { z } from "zod";
import { runSfmToolsJson } from "../sfm_tools.ts";
import type { DataSymbolRef } from "./hexrays.ts";

const hexAddressPattern = /^(?:0x[\da-f]{1,16}|(?=.*\d)[\da-f]{8,16})$/i;

const catchFuncletSchema = z.object({
  address: z.number().int().nonnegative(),
  continuations: z.array(z.number().int().nonnegative()),
});

const peInspectReportSchema = z.object({
  imageBase: z.number().int().nonnegative(),
  imageEnd: z.number().int().nonnegative(),
  funclets: z.record(z.string(), z.array(catchFuncletSchema)),
  constants: z.record(z.string(), z.string().nullable()),
});

export type CatchFuncletInfo = z.infer<typeof catchFuncletSchema>;

export function formatAddress(address: number): string {
  return `0x${address.toString(16)}`;
}

export function isAddress(input: string): boolean {
  return hexAddressPattern.test(input);
}

function constantKey(address: number, kind?: string): string {
  const hex = formatAddress(address);
  return kind ? `${hex}:${kind.toLowerCase()}` : hex;
}

export async function readGameImage(repoRoot: string, path: string) {
  async function runInspect(
    funcletVas: readonly number[],
    constSpecs: readonly DataSymbolRef[],
  ) {
    const args = ["reconstruct", "pe-inspect", "--game-assembly", path];
    for (const va of funcletVas) args.push("--funclet-va", formatAddress(va));
    for (const ref of constSpecs) args.push("--const", constantKey(ref.address, ref.kind));
    const { data } = await runSfmToolsJson({
      repoRoot,
      args,
      schema: peInspectReportSchema,
      cwd: repoRoot,
      label: "PE image inspection",
    });
    return data;
  }

  const initial = await runInspect([], []);
  const base = initial.imageBase;
  const end = initial.imageEnd;

  const funcletCache = new Map<number, CatchFuncletInfo[]>();
  const constantCache = new Map<string, string | null>();

  function parseAddress(input: string): number {
    if (!hexAddressPattern.test(input)) throw new Error(`Invalid hex address: ${input}`);
    const value = Number.parseInt(input, 16);
    if (!Number.isSafeInteger(value)) throw new Error(`Address outside GameAssembly.dll: ${input}`);
    const address = value < base ? base + value : value;
    if (address >= end) throw new Error(`Address outside GameAssembly.dll: ${input}`);
    return address;
  }

  async function ensureLoaded(funcletVas: readonly number[], constants: readonly DataSymbolRef[]): Promise<void> {
    const missingFunclets = [...new Set(funcletVas)].filter((va) => va > base && va < end && !funcletCache.has(va));
    const missingConstants: DataSymbolRef[] = [];
    const seenKeys = new Set<string>();
    for (const ref of constants) {
      if (ref.address < base || ref.address >= end) continue;
      const key = constantKey(ref.address, ref.kind);
      if (constantCache.has(key) || seenKeys.has(key)) continue;
      seenKeys.add(key);
      missingConstants.push(ref);
    }

    if (missingFunclets.length === 0 && missingConstants.length === 0) return;

    const data = await runInspect(missingFunclets, missingConstants);
    for (const va of missingFunclets) {
      funcletCache.set(va, data.funclets[formatAddress(va)] ?? []);
    }
    for (const ref of missingConstants) {
      const key = constantKey(ref.address, ref.kind);
      constantCache.set(key, data.constants[key] ?? null);
    }
  }

  function lookupCachedConstant(address: number, kind?: string): string | null {
    return constantCache.get(constantKey(address, kind)) ?? null;
  }

  async function describeConstants(
    refs: readonly DataSymbolRef[],
  ): Promise<(address: number, kind?: string) => string | null> {
    await ensureLoaded([], refs);
    return lookupCachedConstant;
  }

  async function findCatchFunclets(address: number): Promise<CatchFuncletInfo[]> {
    if (address <= base || address >= end) return [];
    await ensureLoaded([address], []);
    return funcletCache.get(address) ?? [];
  }

  async function inspectNative(
    address: number,
    refs: readonly DataSymbolRef[],
  ): Promise<{ funclets: CatchFuncletInfo[]; describeConstant: (address: number, kind?: string) => string | null }> {
    await ensureLoaded(address > base && address < end ? [address] : [], refs);
    return {
      funclets: funcletCache.get(address) ?? [],
      describeConstant: lookupCachedConstant,
    };
  }

  return {
    base,
    end,
    isAddress,
    parseAddress,
    describeConstants,
    findCatchFunclets,
    inspectNative,
  };
}
