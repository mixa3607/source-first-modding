import { z } from "zod";
import { runSfmToolsJson } from "../sfm_tools.ts";

const hexAddressPattern = /^(?:0x[\da-f]{1,16}|(?=.*\d)[\da-f]{8,16})$/i;

const catchFuncletSchema = z.object({
  address: z.number().int().nonnegative(),
  continuations: z.array(z.number().int().nonnegative()),
  isCatchAll: z.boolean().default(false),
});

const peInspectReportSchema = z.object({
  imageBase: z.number().int().nonnegative(),
  imageEnd: z.number().int().nonnegative(),
  funclets: z.record(z.string(), z.array(catchFuncletSchema)),
});

export type CatchFuncletInfo = z.infer<typeof catchFuncletSchema>;

export function formatAddress(address: number): string {
  return `0x${address.toString(16)}`;
}

export function isAddress(input: string): boolean {
  return hexAddressPattern.test(input);
}

export async function readGameImage(repoRoot: string, path: string) {
  async function runInspect(funcletVas: readonly number[]) {
    const args = ["reconstruct", "pe-inspect", "--game-assembly", path];
    for (const va of funcletVas) args.push("--funclet-va", formatAddress(va));
    const { data } = await runSfmToolsJson({
      repoRoot,
      args,
      schema: peInspectReportSchema,
      cwd: repoRoot,
      label: "PE image inspection",
    });
    return data;
  }

  const initial = await runInspect([]);
  const base = initial.imageBase;
  const end = initial.imageEnd;

  const funcletCache = new Map<number, CatchFuncletInfo[]>();

  function parseAddress(input: string): number {
    if (!hexAddressPattern.test(input)) throw new Error(`Invalid hex address: ${input}`);
    const value = Number.parseInt(input, 16);
    if (!Number.isSafeInteger(value)) throw new Error(`Address outside GameAssembly.dll: ${input}`);
    const address = value < base ? base + value : value;
    if (address >= end) throw new Error(`Address outside GameAssembly.dll: ${input}`);
    return address;
  }

  async function findCatchFunclets(address: number): Promise<CatchFuncletInfo[]> {
    if (address <= base || address >= end) return [];
    if (!funcletCache.has(address)) {
      const data = await runInspect([address]);
      funcletCache.set(address, data.funclets[formatAddress(address)] ?? []);
    }
    return funcletCache.get(address) ?? [];
  }

  return {
    base,
    end,
    isAddress,
    parseAddress,
    findCatchFunclets,
  };
}
