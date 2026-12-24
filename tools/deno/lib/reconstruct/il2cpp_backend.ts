import { formatError } from "../cli.ts";
import type { NativeQuery, ReconstructionBackend, ReconstructLogger } from "./backend.ts";
import { createChecker } from "./checker.ts";
import type { ResolvedKunaConfig } from "./config.ts";
import { openEvidence } from "./evidence.ts";
import { formatAddress, readGameImage } from "./game_image.ts";
import { type KunaEhInfo, openKunaSession } from "./kuna.ts";

export interface Il2CppBackendOptions {
  repoRoot: string;
  assembly: string;
  workspaceRoot: string;
  workDir: string;
  sourceRoot: string;
  gameAssembly: string;
  il2cppDatabase: string;
  recoveryReportPath?: string | null;
  unityDatabase: string | null;
  kuna: ResolvedKunaConfig;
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
  const native = startup.use(
    await openKunaSession({
      kunaBin: options.kuna.binary,
      il2cppDir: options.kuna.il2cppDir,
      gameAssembly: options.gameAssembly,
      ssa: options.kuna.ssa,
      lang: options.kuna.lang,
      logger: options.logger,
    }),
  );
  const prepareCheckBase = createChecker(
    options.repoRoot,
    options.workspaceRoot,
    options.workDir,
    native,
    options.assembly,
    (fullType, address) => evidence.isSharedAddress(fullType, address),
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

  async function disassembleFunclet(address: number, fHex: string, errorPrefix: string): Promise<string | null> {
    try {
      const fDis = await native.disassemble(address, 0, 80);
      if (fDis.text === "") return null;
      return `${fDis.name}\n\`\`\`asm\n${fDis.text}\n\`\`\``;
    } catch (error) {
      return `${errorPrefix} ${fHex}: ${formatError(error)}`;
    }
  }

  async function inspectMethod(fullType: string, query: NativeQuery): Promise<string> {
    const { targets, mode = "pseudocode", raw, instructionOffset, instructionLimit } = query;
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
        const codeFence = !raw && options.kuna.lang === "csharp" ? "csharp" : "c";
        let eh: KunaEhInfo | null | undefined;
        let attachedSet = new Set<number>();
        let cleanDecompileRan = false;
        if (mode !== "disasm") {
          try {
            const code = await native.decompile(address, raw);
            if (!raw) {
              eh = code.eh;
              cleanDecompileRan = true;
              attachedSet = new Set(code.attachedFunclets);
            }
            sections.push(`${code.name}\n\`\`\`${codeFence}\n${code.text}\n\`\`\``);
          } catch (error) {
            sections.push(`Kuna could not decompile ${hex}: ${formatError(error)}`);
          }
        }
        if (mode !== "pseudocode") {
          try {
            const disassembly = await native.disassemble(address, instructionOffset, instructionLimit);
            if (disassembly.text === "") {
              sections.push(
                `${disassembly.name}\nNo instructions at offset ${instructionOffset} (function has ${disassembly.totalInstructions} instructions).`,
              );
            } else {
              sections.push(`${disassembly.name}\n\`\`\`asm\n${disassembly.text}\n\`\`\``);
              if (disassembly.nextOffset !== null) {
                sections.push(`More instructions: set instructionOffset to ${disassembly.nextOffset}.`);
              }
            }
          } catch (error) {
            sections.push(`Could not disassemble ${hex}: ${formatError(error)}`);
          }
        }
        if (eh === undefined) {
          try {
            eh = await native.getEh(address);
          } catch {
            eh = null;
          }
        }
        const missingFunclets = (eh?.funclets ?? []).filter((f) => !attachedSet.has(f.address));
        if (missingFunclets.length > 0) {
          // When clean decompile already ran, Kuna already tried decompiling every funclet in eh.funclets;
          // only retry decompile when inspecting in raw mode (or if main decompile failed).
          const shouldTryDecompile = mode !== "disasm" && !cleanDecompileRan;
          const decompiledFunclets = shouldTryDecompile
            ? await Promise.all(
              missingFunclets.map(async (funclet) => {
                try {
                  return { funclet, code: await native.decompile(funclet.address, raw) };
                } catch {
                  return { funclet, code: null };
                }
              }),
            )
            : missingFunclets.map((funclet) => ({ funclet, code: null }));

          for (const { funclet, code: fCode } of decompiledFunclets) {
            const fHex = formatAddress(funclet.address);
            const contNote = funclet.continuations.length > 0
              ? ` (continues at ${funclet.continuations.map(formatAddress).join(", ")})`
              : "";
            const header = funclet.is_catch_all
              ? `#### Catch-all / finally funclet @ ${fHex}${contNote} (NOTE: if it rethrows without \`il2cpp_class_is_assignable_from\`, this is a \`finally\` block, not \`catch {}\`)`
              : `#### Catch funclet @ ${fHex}${contNote}`;
            sections.push(header);
            if (fCode) {
              sections.push(`${fCode.name}\n\`\`\`${codeFence}\n${fCode.text}\n\`\`\``);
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
    prepareCheck(fullType: string, sourcePath: string, factsPath: string | null) {
      if (!factsPath) {
        throw new Error("IL2CPP reconstruction check requires a nativeFactsPath");
      }
      const addresses = getTargetAddresses(fullType);
      return prepareCheckBase(fullType, addresses, sourcePath, factsPath);
    },
    async [Symbol.asyncDispose]() {
      await resources.disposeAsync();
    },
  };
}
