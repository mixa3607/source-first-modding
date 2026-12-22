import { exists } from "@std/fs";
import { McpServer } from "@modelcontextprotocol/sdk/server/mcp.js";
import { join } from "@std/path";
import { z } from "zod";
import type { Semaphore } from "../lib/concurrency.ts";
import { ActiveTaskTracker, runMcpTool, startAuthenticatedMcpHttpServer } from "../lib/mcp.ts";
import { removeIfExists } from "../lib/paths.ts";
import { compactLineDiff } from "./diff.ts";
import { readUnityIncludeFile, resolveUnityIncludeDirs } from "./include_reader.ts";
import { checkShader, decompileDxbc, formatCheckReport, type ShaderCheckResult } from "./sfm_shader.ts";

export interface ActiveShaderTask {
  readonly shaderName: string;
  readonly slug: string;
  readonly contractPath: string;
  readonly candidatePath: string;
  readonly extractedShaderDir: string;
  readonly compiledDir: string;
  readonly notesPath: string;
  readonly origHlslByKey: ReadonlyMap<string, string>;
  checkCalls: number;
  inspectCalls: number;
  includeReads: number;
  notesCount: number;
  lastResult: ShaderCheckResult | null;
}

export interface ShaderSlotHandle {
  current: ActiveShaderTask | null;
  readonly mutex: Semaphore;
}

export interface ShaderCheckMcpServerHandle extends AsyncDisposable {
  url: string;
  close: () => Promise<void>;
}

const SAFE_TAG_RE = /^[A-Za-z0-9._-]+$/;
const MAX_INSPECT_LINES = 220;

function capLines(text: string, maxLines: number): string {
  const lines = text.split("\n");
  if (lines.length <= maxLines) return text;
  return `${lines.slice(0, maxLines).join("\n")}\n... (${lines.length - maxLines} more lines truncated)`;
}

export async function startShaderCheckMcpServer(options: {
  repoRoot: string;
  unityDir: string | null;
  unityProjectDir: string | null;
  decompiler: string | null;
  checkTimeoutSeconds: number;
  verifySemaphore: Semaphore;
  entries: ReadonlyMap<string, ShaderSlotHandle>;
  signal?: AbortSignal;
}): Promise<ShaderCheckMcpServerHandle> {
  const tracker = new ActiveTaskTracker();
  const includeRoots = await resolveUnityIncludeDirs(options.unityDir, options.unityProjectDir);
  let closing = false;

  function requireActiveTask(handle: ShaderSlotHandle): ActiveShaderTask {
    if (closing) {
      throw new Error("Shader MCP server is shutting down.");
    }
    if (!handle.current) {
      throw new Error("No active shader is bound to this worker slot.");
    }
    return handle.current;
  }

  const http = startAuthenticatedMcpHttpServer<ShaderSlotHandle>({
    entries: options.entries,
    createServer: (handle) => {
      const server = new McpServer({ name: "shader-check", version: "1.0.0" });

      server.registerTool(
        "check_shader",
        {
          description:
            "Compile candidate.shader with UnityShaderCompiler.exe, verify DXBC VS->PS linkage and material bindings (VS+PS), and evaluate headless D3D11 WARP pixel/MRT/depth equivalence against original game DXBC.",
        },
        () =>
          tracker.track(
            runMcpTool("check_shader", () =>
              handle.mutex.run(async () => {
                const ctx = requireActiveTask(handle);
                ctx.checkCalls++;
                await removeIfExists(ctx.compiledDir, { recursive: true });
                await Deno.mkdir(ctx.compiledDir, { recursive: true });

                const result = await options.verifySemaphore.run(
                  () =>
                    checkShader({
                      repoRoot: options.repoRoot,
                      contractPath: ctx.contractPath,
                      shaderPath: ctx.candidatePath,
                      unityDir: options.unityDir,
                      projectDir: options.unityProjectDir,
                      timeoutSeconds: options.checkTimeoutSeconds,
                      dumpDxbcDir: ctx.compiledDir,
                      signal: options.signal,
                    }),
                  options.signal,
                );
                ctx.lastResult = result;
                return { content: [{ type: "text" as const, text: formatCheckReport(result) }] };
              }, options.signal)),
          ),
      );

      server.registerTool(
        "inspect_compiled_variant",
        {
          description:
            "Decompile your own compiled candidate DXBC for a specific (pass, tag, stage) using 3Dmigoto with Unity symbol annotations and diff it against the original game DXBC. Call this after check_shader fails on a variant to see the exact compiled instruction/binding differences.",
          inputSchema: {
            pass: z.number().int().min(0).describe("Pass index (e.g. 0)"),
            tag: z.string().min(1).describe("Variant tag from check_shader output (e.g. 'base', 'kw_FOG_EXP2')"),
            stage: z.enum(["vs", "ps"]).default("ps").describe("Shader stage to inspect ('vs' or 'ps')"),
          },
        },
        ({ pass, tag, stage }: { pass: number; tag: string; stage: "vs" | "ps" }) =>
          tracker.track(
            runMcpTool("inspect_compiled_variant", () =>
              handle.mutex.run(async () => {
                if (!SAFE_TAG_RE.test(tag)) {
                  return { content: [{ type: "text" as const, text: `Invalid variant tag '${tag}'.` }] };
                }
                const ctx = requireActiveTask(handle);
                ctx.inspectCalls++;
                const stem = `p${pass}_${stage}_${tag}`;
                const vr = ctx.lastResult?.variants.find((v) => v.pass === pass && v.tag === tag);
                if (vr && (stage === "vs" ? !vr.vsCompileOk : !vr.psCompileOk)) {
                  return {
                    content: [{
                      type: "text" as const,
                      text:
                        `Stage ${stage.toUpperCase()} for pass=${pass} tag='${tag}' failed to compile on the latest check_shader run; fix the compile error first.`,
                    }],
                  };
                }

                const candDxbcPath = join(ctx.compiledDir, `${stem}.dxbc`);
                const candBindingsPath = join(ctx.compiledDir, `${stem}.bindings.json`);
                if (!(await exists(candDxbcPath, { isFile: true }))) {
                  return {
                    content: [{
                      type: "text" as const,
                      text:
                        `Compiled DXBC '${stem}.dxbc' not found. Run check_shader first (and ensure pass=${pass} tag='${tag}' compiled successfully).`,
                    }],
                  };
                }

                const bindingsArg = (await exists(candBindingsPath, { isFile: true })) ? candBindingsPath : undefined;
                const decomp = await decompileDxbc({
                  repoRoot: options.repoRoot,
                  dxbcPath: candDxbcPath,
                  bindingsPath: bindingsArg,
                  decompiler: options.decompiler,
                  signal: options.signal,
                });
                if (!decomp.decompiledOk || !decomp.annotatedHlsl) {
                  return {
                    content: [{ type: "text" as const, text: `3Dmigoto failed to decompile '${stem}.dxbc'.` }],
                  };
                }

                const out: string[] = [`# Compiled Candidate Inspection: p${pass} ${stage.toUpperCase()} (${tag})`];
                if (vr) {
                  const newBytes = stage === "vs" ? vr.vsDxbcBytes : vr.psDxbcBytes;
                  const origBytes = stage === "vs" ? vr.origVsDxbcBytes : vr.origPsDxbcBytes;
                  if (origBytes !== undefined) {
                    out.push(`- DXBC size: new=${newBytes}B vs orig=${origBytes}B`);
                  }
                  if (vr.bindingHints && vr.bindingHints.length > 0) {
                    out.push("- Binding hints:");
                    for (const h of vr.bindingHints) out.push(`  - ${h}`);
                  }
                }

                const origHlslPath = ctx.origHlslByKey.get(`${pass}:${stage}:${tag}`);
                if (origHlslPath && await exists(origHlslPath, { isFile: true })) {
                  const origHlsl = await Deno.readTextFile(origHlslPath);
                  const diff = compactLineDiff(origHlsl, decomp.annotatedHlsl);
                  out.push(
                    "\n## Unified Diff (orig -> your compiled candidate)",
                    "```diff",
                    capLines(diff, MAX_INSPECT_LINES),
                    "```",
                  );
                } else {
                  out.push(
                    "\n## Your Compiled Annotated HLSL",
                    "```hlsl",
                    capLines(decomp.annotatedHlsl, MAX_INSPECT_LINES),
                    "```",
                  );
                }

                return { content: [{ type: "text" as const, text: out.join("\n") }] };
              }, options.signal)),
          ),
      );

      server.registerTool(
        "read_shader_include",
        {
          description:
            "Read a Unity built-in CGIncludes file (e.g. 'UnityStandardCore.cginc', 'UnityStandardShadow.cginc', 'UnityCG.cginc') or Unity RP package shader library include (e.g. 'Packages/com.unity.render-pipelines.universal/ShaderLibrary/Lighting.hlsl'). Read-only and restricted to Unity engine/package headers.",
          inputSchema: {
            path: z.string().min(1).describe(
              "Include path as written in #include (e.g. 'UnityStandardCore.cginc' or 'Packages/com.unity.render-pipelines.universal/ShaderLibrary/Core.hlsl')",
            ),
            offset: z.number().int().min(1).default(1).describe("1-based starting line number (default: 1)"),
            limit: z.number().int().min(1).max(1200).default(600).describe(
              "Max lines to return (1..1200, default: 600)",
            ),
          },
        },
        ({ path, offset, limit }: { path: string; offset: number; limit: number }) =>
          tracker.track(
            runMcpTool("read_shader_include", async () => {
              const ctx = requireActiveTask(handle);
              ctx.includeReads++;
              const text = await readUnityIncludeFile(path, offset, limit, includeRoots);
              return { content: [{ type: "text" as const, text }] };
            }),
          ),
      );

      server.registerTool(
        "report_note",
        {
          description:
            "Record a diagnostic note or complaint (verifier quirk, suspicious 3Dmigoto output, missing include, or tricky workaround) to notes.jsonl for post-run audit.",
          inputSchema: {
            category: z.enum(["verifier-bug", "decompiler-artifact", "missing-include", "workaround", "blocker"])
              .describe("Note category"),
            message: z.string().min(1).max(2000).describe("Concise explanation of the issue or workaround"),
          },
        },
        ({ category, message }: { category: string; message: string }) =>
          tracker.track(
            runMcpTool("report_note", async () => {
              const ctx = requireActiveTask(handle);
              ctx.notesCount++;
              const record = {
                timestamp: new Date().toISOString(),
                shader: ctx.shaderName,
                slug: ctx.slug,
                category,
                message,
              };
              await Deno.writeTextFile(ctx.notesPath, `${JSON.stringify(record)}\n`, { append: true });
              return { content: [{ type: "text" as const, text: `Recorded note (${category}).` }] };
            }),
          ),
      );

      return server;
    },
  });

  const close = async () => {
    closing = true;
    await http.close();
    await tracker.drain();
  };

  return {
    url: http.url,
    close,
    [Symbol.asyncDispose]: close,
  };
}
