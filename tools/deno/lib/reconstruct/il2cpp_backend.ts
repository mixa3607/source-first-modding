import { formatError } from "../cli.ts";
import type { NativeQuery, ReconstructionBackend, ReconstructLogger } from "./backend.ts";
import { createChecker } from "./checker.ts";
import { openEvidence } from "./evidence.ts";
import { type CatchFuncletInfo, formatAddress, readGameImage } from "./game_image.ts";
import {
  annotateDisassembly,
  cleanHexRays,
  collectDataSymbolRefs,
  type DataSymbolRef,
  type HexRaysHelpers,
} from "./hexrays.ts";
import { openIdaSession } from "./ida.ts";

export interface Il2CppBackendOptions {
  repoRoot: string;
  assembly: string;
  workspaceRoot: string;
  workDir: string;
  sourceRoot: string;
  gameAssembly: string;
  idaDatabase: string;
  il2cppDatabase: string;
  recoveryReportPath?: string | null;
  unityDatabase: string | null;
  idaUrl: URL;
  hexraysHelpers: HexRaysHelpers;
  logger?: ReconstructLogger;
}

export async function openIl2CppBackend(options: Il2CppBackendOptions): Promise<ReconstructionBackend> {
  await using startup = new AsyncDisposableStack();
  const evidence = startup.use(
    openEvidence({
      il2cppDatabase: options.il2cppDatabase,
      unityDatabase: options.unityDatabase,
      sourceRoot: await Deno.realPath(options.sourceRoot),
      assembly: options.assembly,
      recoveryReportPath: options.recoveryReportPath ?? null,
    }),
  );
  const image = await readGameImage(options.repoRoot, options.gameAssembly);
  const ida = startup.use(
    await openIdaSession(options.idaUrl, options.idaDatabase, options.workDir, image, {
      configuredHelpers: options.hexraysHelpers,
      logger: options.logger,
    }),
  );
  const prepareCheckBase = createChecker(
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

  const hexraysHelpers = ida.hexraysHelpers;

  async function disassembleFunclet(address: number, fHex: string, errorPrefix: string): Promise<string | null> {
    try {
      const fDis = await ida.disassemble(address, 0, 80);
      if (fDis.text === "") return null;
      return `${fDis.name}\n\`\`\`asm\n${annotateDisassembly(fDis.text, evidence.resolveStringLiteral)}\n\`\`\``;
    } catch (error) {
      return `${errorPrefix} ${fHex}: ${formatError(error)}`;
    }
  }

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
        let prefetchedFunclets: CatchFuncletInfo[] | undefined;
        if (mode !== "disasm") {
          try {
            const code = await ida.decompile(address);
            if (raw) {
              sections.push(`${code.name}\n\`\`\`c\n${code.text}\n\`\`\``);
            } else {
              const nativeInfo = await image.inspectNative(address, collectDataSymbolRefs(code.text));
              prefetchedFunclets = nativeInfo.funclets;
              const body = cleanHexRays(
                code.text,
                evidence.resolveStringLiteral,
                nativeInfo.describeConstant,
                hexraysHelpers,
              );
              sections.push(`${code.name}\n\`\`\`c\n${body}\n\`\`\``);
            }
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
        const funclets = prefetchedFunclets ?? await image.findCatchFunclets(address);
        if (funclets.length > 0) {
          const decompiledFunclets = mode !== "disasm"
            ? await Promise.all(
              funclets.map(async (funclet) => {
                try {
                  return { funclet, code: await ida.decompile(funclet.address) };
                } catch {
                  return { funclet, code: null };
                }
              }),
            )
            : funclets.map((funclet) => ({ funclet, code: null }));

          let describeFuncletConstant: ((address: number, kind?: string) => string | null) | undefined;
          if (mode !== "disasm" && !raw) {
            const allRefs: DataSymbolRef[] = [];
            for (const entry of decompiledFunclets) {
              if (entry.code) allRefs.push(...collectDataSymbolRefs(entry.code.text));
            }
            if (allRefs.length > 0) {
              describeFuncletConstant = await image.describeConstants(allRefs);
            }
          }

          for (const { funclet, code: fCode } of decompiledFunclets) {
            const fHex = formatAddress(funclet.address);
            const contNote = funclet.continuations.length > 0
              ? ` (continues at ${funclet.continuations.map(formatAddress).join(", ")})`
              : "";
            sections.push(`#### Catch funclet @ ${fHex}${contNote}`);
            if (fCode) {
              const fBody = raw ? fCode.text : cleanHexRays(
                fCode.text,
                evidence.resolveStringLiteral,
                describeFuncletConstant ?? (() => null),
                hexraysHelpers,
              );
              sections.push(`${fCode.name}\n\`\`\`c\n${fBody}\n\`\`\``);
            } else {
              const errorPrefix = mode !== "disasm"
                ? "Could not inspect catch funclet"
                : "Could not disassemble catch funclet";
              const disasm = await disassembleFunclet(funclet.address, fHex, errorPrefix);
              if (disasm) sections.push(disasm);
            }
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
