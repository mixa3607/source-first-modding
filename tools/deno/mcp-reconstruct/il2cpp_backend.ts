import { formatError } from "../lib/cli.ts";
import type { NativeQuery, ReconstructionBackend } from "./backend.ts";
import { createChecker } from "./checker.ts";
import { openEvidence } from "./evidence.ts";
import { formatAddress, readGameImage } from "./game_image.ts";
import { annotateDisassembly, cleanHexRays, emptyHexRaysHelpers, type HexRaysHelpers } from "./hexrays.ts";
import { openIdaSession } from "./ida.ts";

export interface Il2CppBackendOptions {
  repoRoot: string;
  assembly: string;
  checkerDll: string;
  workspaceRoot: string;
  workDir: string;
  sourceRoot: string;
  gameAssembly: string;
  idaDatabase: string;
  il2cppDatabase: string;
  unityDatabase: string | null;
  idaUrl: URL;
  hexraysHelpers: HexRaysHelpers;
  log?: (level: "info" | "warn", message: string) => void;
}

export async function openIl2CppBackend(options: Il2CppBackendOptions): Promise<ReconstructionBackend> {
  await using startup = new AsyncDisposableStack();
  const evidence = startup.use(
    openEvidence({
      il2cppDatabase: options.il2cppDatabase,
      unityDatabase: options.unityDatabase,
      sourceRoot: await Deno.realPath(options.sourceRoot),
      assembly: options.assembly,
    }),
  );
  const image = await readGameImage(options.gameAssembly);
  const ida = startup.use(
    await openIdaSession(options.idaUrl, options.idaDatabase, options.workDir, image, {
      configuredHelpers: options.hexraysHelpers,
      log: options.log,
    }),
  );
  const prepareCheckBase = createChecker(
    options.checkerDll,
    options.repoRoot,
    options.workspaceRoot,
    options.workDir,
    ida,
    evidence.resolveStringLiteral,
    options.assembly,
  );
  const addressesByType = new Map<string, number[]>();

  function getTargetAddresses(fullType: string): number[] {
    let cached = addressesByType.get(fullType);
    if (!cached) {
      cached = [...new Set(evidence.getMethodAddresses(fullType).map(({ ea }) => image.parseAddress(ea)))];
      if (cached.length === 0) {
        throw new Error(`No native method addresses for ${options.assembly} type '${fullType}'`);
      }
      addressesByType.set(fullType, cached);
    }
    return cached;
  }

  const hexraysHelpers = ida.hexraysHelpers ?? emptyHexRaysHelpers;

  async function inspectMethod(fullType: string, query: NativeQuery): Promise<string> {
    const { targets, mode, raw, instructionOffset, instructionLimit } = query;
    const limit = targets.length > 1 ? 2 : 4;
    const seen = new Set<number>();
    const sections: string[] = [];
    for (const target of targets) {
      const matches = image.isAddress(target)
        ? [{ ea: target, label: target }]
        : evidence.getMethodAddresses(fullType, target);
      if (matches.length === 0) sections.push(`No method matched '${target}'.`);
      for (const { ea, label } of matches.slice(0, limit)) {
        let address: number;
        try {
          address = image.parseAddress(ea);
        } catch (error) {
          sections.push(`### ${label}: ${formatError(error)}`);
          continue;
        }
        const hex = formatAddress(address);
        if (seen.has(address)) {
          sections.push(`### ${label}: shares address ${hex} with an earlier match`);
          continue;
        }
        seen.add(address);
        sections.push(`### ${label} @ ${hex}`);
        if (mode !== "disasm") {
          try {
            const code = await ida.decompile(address);
            const body = raw
              ? code.text
              : cleanHexRays(code.text, evidence.resolveStringLiteral, image.describeConstant, hexraysHelpers);
            sections.push(`${code.name}\n\`\`\`c\n${body}\n\`\`\``);
          } catch (error) {
            sections.push(`Hex-Rays could not decompile ${hex}: ${formatError(error)}`);
          }
        }
        if (mode !== "pseudocode") {
          try {
            const disassembly = await ida.disassemble(address, instructionOffset, instructionLimit);
            if (disassembly.text === "") {
              sections.push(
                `${disassembly.name}\nNo instructions at offset ${instructionOffset} (function has ${disassembly.totalInstructions} instructions).`,
              );
            } else {
              const text = annotateDisassembly(disassembly.text, evidence.resolveStringLiteral);
              sections.push(`${disassembly.name}\n\`\`\`asm\n${text}\n\`\`\``);
              if (disassembly.nextOffset !== null) {
                sections.push(`More instructions: set instructionOffset to ${disassembly.nextOffset}.`);
              }
            }
          } catch (error) {
            sections.push(`Could not disassemble ${hex}: ${formatError(error)}`);
          }
        }
      }
      if (matches.length > limit) {
        const extra = matches.slice(limit).map(({ ea, label }) => `${ea} ${label}`).join(", ");
        sections.push(`More matches (select an address): ${extra}`);
      }
    }
    return sections.join("\n\n");
  }

  const resources = startup.move();
  return {
    kind: "il2cpp",
    evidence,
    validateTask(fullType: string) {
      getTargetAddresses(fullType);
    },
    inspectMethod,
    prepareCheck(fullType: string, sourcePath: string, factsPath: string) {
      const addresses = getTargetAddresses(fullType);
      return prepareCheckBase(fullType, addresses, sourcePath, factsPath);
    },
    async [Symbol.asyncDispose]() {
      await resources.disposeAsync();
    },
  };
}
