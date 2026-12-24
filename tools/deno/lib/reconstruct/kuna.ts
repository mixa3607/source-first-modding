import { TextLineStream } from "@std/streams/text-line-stream";
import { z } from "zod";
import { memoizeAsync } from "../cache.ts";
import { Semaphore } from "../concurrency.ts";
import { createProcessTerminator, drainTextLines, withTimeout } from "../process.ts";
import type { ReconstructLogger } from "./backend.ts";
import type { KunaLang } from "./config.ts";

const finiteNumber = z.number().finite();
const finiteInt = z.number().int().nonnegative();

const nativeFieldAccessSchema = z.object({
  ownerType: z.string().default(""),
  isArg0: z.boolean().default(false),
  isStatic: z.boolean().default(false),
  offset: finiteNumber.default(0),
  size: finiteNumber.default(0),
  kind: z.enum(["read", "write", "rw", "ref"]).catch("read"),
  raw: z.boolean().default(false),
  tainted: z.boolean().default(false),
  isZeroWrite: z.boolean().default(false),
});

const nativeFloatConstSchema = z.object({
  value: finiteNumber.default(0),
  bits: z.string().default(""),
  nbytes: finiteNumber.default(4),
  source: z.string().default(""),
});

const kunaEhFuncletSchema = z.object({
  address: finiteInt,
  continuations: z.array(finiteInt).default([]),
  is_catch_all: z.boolean().default(false),
  type_name: z.string().nullable().optional(),
});

const kunaEhInfoSchema = z.object({
  funclets: z.array(kunaEhFuncletSchema).default([]),
});

const kunaReadyBannerSchema = z.object({
  event: z.literal("ready"),
  load_ms: finiteNumber.optional(),
  functions: finiteNumber.optional(),
  eh_available: z.boolean().optional(),
});

const kunaRpcResponseSchema = z.object({
  id: z.string(),
  ok: z.boolean().optional(),
  result: z.record(z.string(), z.unknown()).optional(),
  error: z.string().nullable().optional(),
});

const kunaDecompileResultSchema = z.object({
  name: z.string().nullable().optional(),
  code: z.string().nullable().optional(),
  raw_code: z.string().nullable().optional(),
  error: z.string().nullable().optional(),
  attached_funclets: z.array(finiteInt).default([]),
  eh: kunaEhInfoSchema.nullable().optional(),
});

const kunaEhRpcResultSchema = z.object({
  eh: kunaEhInfoSchema.nullable().optional(),
});

const kunaDisasmInsnSchema = z.object({
  address: finiteInt,
  size: finiteInt.optional(),
  mnemonic: z.string().nullable().optional(),
  operands: z.string().nullable().optional(),
  text: z.string().nullable().optional(),
});

const kunaDisasmResultSchema = z.object({
  name: z.string().nullable().optional(),
  instructions: z.array(kunaDisasmInsnSchema).default([]),
  truncated: z.boolean().default(false),
});

const kunaRawMethodFactsSchema = z.object({
  address: finiteInt,
  name: z.string().nullable().optional(),
  size: finiteNumber.default(0),
  callees: z.array(z.string()).default([]),
  strings: z.array(z.string()).default([]),
  arg0Type: z.string().default(""),
  fieldAccesses: z.array(nativeFieldAccessSchema).default([]),
  floatConstants: z.array(nativeFloatConstSchema).default([]),
  catchCount: finiteNumber.default(0),
  missing: z.boolean().optional(),
});

const kunaFactsResultSchema = z.object({
  methods: z.array(kunaRawMethodFactsSchema).default([]),
});

export type NativeFieldAccess = z.infer<typeof nativeFieldAccessSchema>;
export type NativeFloatConst = z.infer<typeof nativeFloatConstSchema>;
export type KunaEhInfo = z.infer<typeof kunaEhInfoSchema>;

export interface NativeMethodFacts {
  address: number;
  name: string;
  size: number;
  callees: string[];
  strings: string[];
  arg0Type: string;
  fieldAccesses: NativeFieldAccess[];
  floatConstants: NativeFloatConst[];
  catchCount: number;
  missing?: boolean;
}

export interface NativeDecompileResult {
  name: string;
  text: string;
  eh: KunaEhInfo | null;
  attachedFunclets: number[];
}

export interface NativeDisassembly {
  name: string;
  text: string;
  nextOffset: number | null;
  totalInstructions: number;
}

export interface NativeSession extends AsyncDisposable {
  decompile: (address: number, raw?: boolean) => Promise<NativeDecompileResult>;
  disassemble: (address: number, offset: number, limit: number) => Promise<NativeDisassembly>;
  getEh: (address: number) => Promise<KunaEhInfo | null>;
  collectFacts: (addresses: number[]) => Promise<NativeMethodFacts[]>;
}

export interface OpenKunaSessionOptions {
  kunaBin: string;
  il2cppDir: string;
  gameAssembly: string;
  ssa?: boolean;
  lang?: KunaLang;
  rpcTimeoutMs?: number;
  logger?: ReconstructLogger;
}

const startupTimeoutMs = 60_000;
const defaultRpcTimeoutMs = 60_000;
const closeWaitMs = 5_000;
const shutdownReplyWaitMs = 1_000;
const closeTimeoutMs = 10_000;
const maxStderrBufferLines = 20;
const maxDisasmChunks = 16;

function parseJsonWithSchema<T>(raw: string, schema: z.ZodType<T>, label: string): T {
  let parsed: unknown;
  try {
    parsed = JSON.parse(raw);
  } catch (err) {
    throw new Error(`${label} returned invalid JSON`, { cause: err });
  }
  const result = schema.safeParse(parsed);
  if (!result.success) {
    throw new Error(`${label} failed schema validation: ${z.prettifyError(result.error)}`);
  }
  return result.data;
}

function validatePayload<T>(payload: Record<string, unknown>, schema: z.ZodType<T>, label: string): T {
  const result = schema.safeParse(payload);
  if (!result.success) {
    throw new Error(`${label} failed schema validation: ${z.prettifyError(result.error)}`);
  }
  return result.data;
}

/**
 * Persistent NDJSON client for `kuna serve <GameAssembly.dll> --il2cpp-dir <dir>`.
 */
export async function openKunaSession(options: OpenKunaSessionOptions): Promise<NativeSession> {
  const { kunaBin, il2cppDir, gameAssembly, logger } = options;
  const kunaSsa = options.ssa ?? true;
  const kunaLang = options.lang ?? "c";
  const rpcTimeoutMs = options.rpcTimeoutMs ?? defaultRpcTimeoutMs;

  logger?.info(`Starting Kuna daemon: ${kunaBin} serve ${gameAssembly} --il2cpp-dir ${il2cppDir}`);
  const child = new Deno.Command(kunaBin, {
    args: ["serve", gameAssembly, "--il2cpp-dir", il2cppDir],
    stdin: "piped",
    stdout: "piped",
    stderr: "piped",
  }).spawn();

  const encoder = new TextEncoder();
  const writer = child.stdin.getWriter();
  const lines = child.stdout
    .pipeThrough(new TextDecoderStream())
    .pipeThrough(new TextLineStream())
    .getReader();
  const killer = createProcessTerminator(child, 3_000);

  const recentStderr: string[] = [];
  const stderrDone = drainTextLines(child.stderr, (line) => {
    if (!line.trim()) return;
    recentStderr.push(line);
    if (recentStderr.length > maxStderrBufferLines) recentStderr.shift();
    logger?.warn(`[kuna] ${line}`);
  });

  let transportBroken = false;
  let terminatePromise: Promise<void> | null = null;
  let closePromise: Promise<void> | null = null;

  function formatStderrSuffix(): string {
    return recentStderr.length > 0 ? `\nKuna stderr:\n${recentStderr.join("\n")}` : "";
  }

  function terminateProcess(): Promise<void> {
    if (terminatePromise) return terminatePromise;
    terminatePromise = (async () => {
      try {
        await writer.close();
      } catch {
        // ignore
      }
      try {
        await lines.cancel();
      } catch {
        // ignore
      }
      try {
        lines.releaseLock();
      } catch {
        // ignore
      }

      try {
        await withTimeout(child.status, closeTimeoutMs, "Kuna shutdown timed out");
      } catch {
        killer.stop();
        await child.status.catch(() => {});
      } finally {
        killer.clear();
      }
      await stderrDone;
    })();
    return terminatePromise;
  }

  async function abortTransport(message: string, cause?: unknown): Promise<never> {
    transportBroken = true;
    killer.stop();
    await terminateProcess();
    throw new Error(`${message}${formatStderrSuffix()}`, cause !== undefined ? { cause } : undefined);
  }

  try {
    const readyLine = await withTimeout(
      lines.read(),
      startupTimeoutMs,
      `Timed out waiting for Kuna daemon ready banner after ${startupTimeoutMs} ms`,
    );
    if (readyLine.done || typeof readyLine.value !== "string" || !readyLine.value) {
      await terminateProcess();
      const status = await child.status.catch(() => null);
      const codeSuffix = status ? ` (exit code ${status.code})` : "";
      throw new Error(`Kuna daemon exited before emitting ready banner${codeSuffix}${formatStderrSuffix()}`);
    }
    const ready = parseJsonWithSchema(readyLine.value, kunaReadyBannerSchema, "Kuna startup banner");
    logger?.info(
      `Kuna ready in ${ready.load_ms ?? "?"} ms (functions=${ready.functions ?? "?"}, eh=${
        ready.eh_available ?? false
      })`,
    );
  } catch (err) {
    transportBroken = true;
    killer.stop();
    await terminateProcess();
    throw err;
  }

  const lock = new Semaphore(1);
  let nextId = 1;

  async function rpc(
    method: string,
    params: Record<string, unknown>,
    timeoutMs: number = rpcTimeoutMs,
  ): Promise<Record<string, unknown>> {
    return await lock.run(async () => {
      if (transportBroken || closePromise) throw new Error("Kuna session is already closed");
      const id = String(nextId++);
      let rawLine: string;
      try {
        await withTimeout(
          (async () => {
            await writer.write(encoder.encode(JSON.stringify({ id, method, params }) + "\n"));
            const { value, done } = await lines.read();
            if (done || typeof value !== "string" || !value) {
              throw new Error(`Kuna daemon closed stdout while handling ${method}`);
            }
            rawLine = value;
          })(),
          timeoutMs,
          `Kuna ${method} timed out after ${timeoutMs} ms`,
        );
      } catch (err) {
        const msg = err instanceof Error ? err.message : String(err);
        await abortTransport(msg, err);
      }

      let resp: z.infer<typeof kunaRpcResponseSchema>;
      try {
        resp = parseJsonWithSchema(rawLine!, kunaRpcResponseSchema, `Kuna ${method} response`);
      } catch (err) {
        const msg = err instanceof Error ? err.message : String(err);
        await abortTransport(msg, err);
      }

      if (resp!.id !== id) {
        await abortTransport(`Kuna response id mismatch for ${method}: expected ${id}, got ${resp!.id}`);
      }
      if (resp!.ok === false || resp!.error) {
        throw new Error(`Kuna ${method} error: ${resp!.error ?? "request failed"}`);
      }
      return resp!.result ?? {};
    });
  }

  const decompile = memoizeAsync(
    async (address: number, raw = false): Promise<NativeDecompileResult> => {
      const payload = await rpc("decompile", {
        address,
        clean: !raw,
        eh: !raw,
        ssa: !raw && kunaSsa,
        ...(kunaLang !== "c" && !raw ? { lang: kunaLang } : {}),
        strip_locals: !raw,
        hide_method_info: !raw,
      });
      const res = validatePayload(payload, kunaDecompileResultSchema, "Kuna decompile");
      if (res.error && res.error.trim()) {
        throw new Error(`Kuna decompile failed for 0x${address.toString(16)}: ${res.error}`);
      }
      const text = raw ? (res.raw_code ?? res.code ?? "") : (res.code ?? "");
      if (!text.trim()) {
        throw new Error(`Kuna returned empty pseudocode for 0x${address.toString(16)}`);
      }
      return {
        name: res.name ?? `sub_${address.toString(16)}`,
        text,
        eh: res.eh ?? null,
        attachedFunclets: raw ? [] : res.attached_funclets,
      };
    },
    (address, raw = false) => `${address}:${raw ? "raw" : "clean"}`,
  );

  const getEh = memoizeAsync(
    async (address: number): Promise<KunaEhInfo | null> => {
      const payload = await rpc("eh", { address });
      return validatePayload(payload, kunaEhRpcResultSchema, "Kuna eh").eh ?? null;
    },
    (address) => String(address),
  );

  const disassemble = memoizeAsync(
    async (address: number, offset: number, limit: number): Promise<NativeDisassembly> => {
      // Omit `count` on the initial request so Kuna bounds both `.pdata` and leaf functions by extent.
      const first = validatePayload(await rpc("disassemble", { address }), kunaDisasmResultSchema, "Kuna disassemble");
      const name = first.name ?? `sub_${address.toString(16)}`;
      const insns = [...first.instructions];
      let truncated = first.truncated;
      const end = offset + limit;

      // If Kuna capped a large `.pdata` function at its 1024-instruction derived limit and the caller
      // paginates past it, continue from the next instruction address in bounded chunks.
      let chunks = 1;
      while (truncated && insns.length <= end && chunks < maxDisasmChunks) {
        const last = insns[insns.length - 1];
        if (!last || !last.size || last.size <= 0) break;
        const nextAddr = last.address + last.size;
        const remaining = Math.min(1024, end - insns.length + 1);
        const cont = validatePayload(
          await rpc("disassemble", { address: nextAddr, count: remaining }),
          kunaDisasmResultSchema,
          "Kuna disassemble",
        );
        if (cont.instructions.length === 0) {
          truncated = false;
          break;
        }
        insns.push(...cont.instructions);
        truncated = cont.truncated || cont.instructions.length >= remaining;
        chunks++;
      }

      const slice = insns.slice(offset, end);
      const formatted = slice.map((i) => {
        const body = i.text ?? `${i.mnemonic ?? ""} ${i.operands ?? ""}`.trim();
        return `${i.address.toString(16)}: ${body}`;
      });
      const hasMore = end < insns.length || truncated;
      return {
        name,
        text: formatted.join("\n"),
        nextOffset: hasMore ? end : null,
        totalInstructions: insns.length,
      };
    },
    (address, offset, limit) => `${address}:${offset}:${limit}`,
  );

  async function collectFacts(addresses: number[]): Promise<NativeMethodFacts[]> {
    const timeoutMs = Math.min(300_000, Math.max(rpcTimeoutMs, addresses.length * 3_000));
    const res = validatePayload(await rpc("facts", { addresses }, timeoutMs), kunaFactsResultSchema, "Kuna facts");
    return res.methods.map((m) => ({
      address: m.address,
      name: m.name ?? `sub_${m.address.toString(16)}`,
      size: m.size,
      callees: m.callees,
      strings: m.strings,
      arg0Type: m.arg0Type,
      fieldAccesses: m.fieldAccesses,
      floatConstants: m.floatConstants,
      catchCount: m.catchCount,
      ...(m.missing ? { missing: true } : {}),
    }));
  }

  function isBroken(): boolean {
    return transportBroken;
  }

  function close(): Promise<void> {
    if (closePromise) return closePromise;
    closePromise = (async () => {
      if (isBroken()) {
        await terminateProcess();
        return;
      }
      const release = await lock.tryAcquire(closeWaitMs);
      try {
        if (release && !isBroken()) {
          try {
            await writer.write(
              encoder.encode(JSON.stringify({ id: "shutdown", method: "shutdown", params: {} }) + "\n"),
            );
            await withTimeout(lines.read(), shutdownReplyWaitMs, "shutdown reply timeout").catch(() => {});
          } catch {
            // ignore if already exited
          }
        } else {
          killer.stop();
        }
        await terminateProcess();
      } finally {
        release?.[Symbol.dispose]();
      }
    })();
    return closePromise;
  }

  return {
    decompile,
    disassemble,
    getEh,
    collectFacts,
    [Symbol.asyncDispose]: close,
  };
}
