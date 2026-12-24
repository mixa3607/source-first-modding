import { z } from "zod";
import { runSfmToolsJson } from "../sfm_tools.ts";

const hexAddressPattern = /^(?:0x[\da-f]{1,16}|(?=.*\d)[\da-f]{8,16})$/i;

const peInspectReportSchema = z.object({
  imageBase: z.number().int().nonnegative(),
  imageEnd: z.number().int().nonnegative(),
});

export function formatAddress(address: number): string {
  return `0x${address.toString(16)}`;
}

export function isAddress(input: string): boolean {
  return hexAddressPattern.test(input);
}

export async function readGameImage(repoRoot: string, path: string) {
  const { data } = await runSfmToolsJson({
    repoRoot,
    args: ["reconstruct", "pe-inspect", "--game-assembly", path],
    schema: peInspectReportSchema,
    cwd: repoRoot,
    label: "PE image inspection",
  });
  const base = data.imageBase;
  const end = data.imageEnd;

  function parseAddress(input: string): number {
    if (!hexAddressPattern.test(input)) throw new Error(`Invalid hex address: ${input}`);
    const value = Number.parseInt(input, 16);
    if (!Number.isSafeInteger(value)) throw new Error(`Address outside GameAssembly.dll: ${input}`);
    const address = value < base ? base + value : value;
    if (address >= end) throw new Error(`Address outside GameAssembly.dll: ${input}`);
    return address;
  }

  return {
    base,
    end,
    isAddress,
    parseAddress,
  };
}
