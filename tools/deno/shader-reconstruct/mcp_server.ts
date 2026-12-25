import { exists } from "@std/fs";
import { McpServer } from "@modelcontextprotocol/sdk/server/mcp.js";
import { join } from "@std/path";
import { z } from "zod";
import type { Semaphore } from "../lib/concurrency.ts";
import { ActiveTaskTracker, runMcpTool, startAuthenticatedMcpHttpServer } from "../lib/mcp.ts";
import { removeIfExists } from "../lib/paths.ts";
import type { ReconstructKind } from "./config.ts";
import { compactLineDiff } from "./diff.ts";
import { readUnityIncludeFile, resolveUnityIncludeDirs } from "./include_reader.ts";
import {
  checkCompute,
  checkShader,
  type ComputeCheckResult,
  decompileDxbc,
  formatCheckReport,
  formatComputeCheckReport,
  type ShaderCheckResult,
} from "./sfm_shader.ts";

export interface ActiveShaderTask {
  readonly kind: ReconstructKind;
  readonly shaderName: string;
  readonly slug: string;
  readonly contractPath: string;
  readonly candidatePath: string;
  readonly extractedShaderDir: string;
  readonly compiledDir: string;
  readonly notesPath: string;
  readonly origHlslByKey: ReadonlyMap<string, string>;
  readonly kernelIndexByName?: ReadonlyMap<string, number>;
  checkCalls: number;
  inspectCalls: number;
  includeReads: number;
  notesCount: number;
  lastResult: ShaderCheckResult | null;
  lastComputeResult: ComputeCheckResult | null;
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

async function findCompiledKernelFiles(
  compiledDir: string,
  kernelName: string,
  tag: string,
  kernelIndex?: number,
): Promise<{ dxbcPath: string; bindingsPath?: string } | null> {
  const safeKernel = kernelName.replace(/[^A-Za-z0-9._-]/g, "_");
  const stems: string[] = [];
  if (kernelIndex !== undefined) {
    stems.push(`k${kernelIndex}_${safeKernel}_${tag}`);
  }
  stems.push(`${safeKernel}_${tag}`, `cs_${safeKernel}_${tag}`);

  for (const stem of stems) {
    const dxbcPath = join(compiledDir, `${stem}.dxbc`);
    if (await exists(dxbcPath, { isFile: true })) {
      const bindingsCandidate = join(compiledDir, `${stem}.bindings.json`);
      const bindingsPath = (await exists(bindingsCandidate, { isFile: true })) ? bindingsCandidate : undefined;
      return { dxbcPath, bindingsPath };
    }
  }
  return null;
}

export async function startShaderCheckMcpServer(options: {
  repoRoot: string;
  kind?: ReconstructKind;
  unityDir: string | null;
  unityProjectDir: string | null;
  decompiler: string | null;
  checkTimeoutSeconds: number;
  verifySemaphore: Semaphore;
  entries: ReadonlyMap<string, ShaderSlotHandle>;
  signal?: AbortSignal;
}): Promise<ShaderCheckMcpServerHandle> {
  const mode = options.kind ?? "shader";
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
      const server = new McpServer({
        name: mode === "compute" ? "compute-check" : "shader-check",
        version: "2.0.0",
      });

      if (mode === "shader") {
        server.registerTool(
          "check_shader",
          {
            description:
              "Compile candidate.shader with UnityShaderCompiler.exe, verify DXBC stage linkage and material/buffer/UAV bindings, and evaluate headless D3D11 WARP pixel/MRT/depth equivalence against original game DXBC.",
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
              stage: z.enum(["vs", "ps", "gs", "hs", "ds"]).default("ps").describe(
                "Shader stage to inspect ('vs', 'ps', 'gs', 'hs', or 'ds')",
              ),
            },
          },
          ({ pass, tag, stage }: { pass: number; tag: string; stage: "vs" | "ps" | "gs" | "hs" | "ds" }) =>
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
                  const stageFailed = vr && (
                    (stage === "vs" && !vr.vsCompileOk) ||
                    (stage === "ps" && !vr.psCompileOk) ||
                    (stage === "gs" && vr.gsCompileOk === false) ||
                    (stage === "hs" && vr.hsCompileOk === false) ||
                    (stage === "ds" && vr.dsCompileOk === false)
                  );
                  if (stageFailed) {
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
                    const newBytes = stage === "vs"
                      ? vr.vsDxbcBytes
                      : stage === "ps"
                      ? vr.psDxbcBytes
                      : stage === "gs"
                      ? vr.gsDxbcBytes
                      : stage === "hs"
                      ? vr.hsDxbcBytes
                      : vr.dsDxbcBytes;
                    const origBytes = stage === "vs"
                      ? vr.origVsDxbcBytes
                      : stage === "ps"
                      ? vr.origPsDxbcBytes
                      : stage === "gs"
                      ? vr.origGsDxbcBytes
                      : stage === "hs"
                      ? vr.origHsDxbcBytes
                      : vr.origDsDxbcBytes;
                    if (newBytes != null && origBytes != null) {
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
      } else {
        server.registerTool(
          "check_compute",
          {
            description:
              "Compile candidate.compute with UnityShaderCompiler.exe, verify exact [numthreads] and resource bindings, and run headless D3D11 WARP compute dispatch UAV readback equivalence against original game cs_5_0 DXBC.",
          },
          () =>
            tracker.track(
              runMcpTool("check_compute", () =>
                handle.mutex.run(async () => {
                  const ctx = requireActiveTask(handle);
                  ctx.checkCalls++;
                  await removeIfExists(ctx.compiledDir, { recursive: true });
                  await Deno.mkdir(ctx.compiledDir, { recursive: true });

                  const result = await options.verifySemaphore.run(
                    () =>
                      checkCompute({
                        repoRoot: options.repoRoot,
                        contractPath: ctx.contractPath,
                        computePath: ctx.candidatePath,
                        unityDir: options.unityDir,
                        projectDir: options.unityProjectDir,
                        timeoutSeconds: options.checkTimeoutSeconds,
                        dumpDxbcDir: ctx.compiledDir,
                        signal: options.signal,
                      }),
                    options.signal,
                  );
                  ctx.lastComputeResult = result;
                  return { content: [{ type: "text" as const, text: formatComputeCheckReport(result) }] };
                }, options.signal)),
            ),
        );

        server.registerTool(
          "inspect_compiled_kernel",
          {
            description:
              "Decompile your own compiled candidate cs_5_0 DXBC for a specific (kernel, tag) using 3Dmigoto and diff it against the original game DXBC.",
            inputSchema: {
              kernel: z.string().min(1).describe("Kernel name (e.g. 'KEyeHistogram')"),
              tag: z.string().min(1).default("base").describe("Variant tag (default: 'base')"),
            },
          },
          ({ kernel, tag }: { kernel: string; tag: string }) =>
            tracker.track(
              runMcpTool("inspect_compiled_kernel", () =>
                handle.mutex.run(async () => {
                  if (!SAFE_TAG_RE.test(kernel) || !SAFE_TAG_RE.test(tag)) {
                    return {
                      content: [{ type: "text" as const, text: `Invalid kernel '${kernel}' or tag '${tag}'.` }],
                    };
                  }
                  const ctx = requireActiveTask(handle);
                  ctx.inspectCalls++;
                  const kr = ctx.lastComputeResult?.kernels.find((k) => k.kernel === kernel && k.tag === tag);
                  if (kr && !kr.csCompileOk) {
                    return {
                      content: [{
                        type: "text" as const,
                        text:
                          `Kernel '${kernel}' (${tag}) failed to compile on the latest check_compute run; fix the compile error first.`,
                      }],
                    };
                  }

                  const kernelIdx = ctx.kernelIndexByName?.get(kernel);
                  const found = await findCompiledKernelFiles(ctx.compiledDir, kernel, tag, kernelIdx);
                  if (!found) {
                    return {
                      content: [{
                        type: "text" as const,
                        text:
                          `Compiled DXBC for kernel '${kernel}' (${tag}) not found. Run check_compute first (and ensure the kernel compiled successfully).`,
                      }],
                    };
                  }

                  const decomp = await decompileDxbc({
                    repoRoot: options.repoRoot,
                    dxbcPath: found.dxbcPath,
                    bindingsPath: found.bindingsPath,
                    decompiler: options.decompiler,
                    signal: options.signal,
                  });
                  if (!decomp.decompiledOk || !decomp.annotatedHlsl) {
                    return {
                      content: [{
                        type: "text" as const,
                        text: `3Dmigoto failed to decompile '${found.dxbcPath}'.`,
                      }],
                    };
                  }

                  const out: string[] = [`# Compiled Kernel Inspection: ${kernel} (${tag})`];
                  if (kr) {
                    out.push(`- DXBC size: new=${kr.csDxbcBytes}B vs orig=${kr.origCsDxbcBytes}B`);
                    if (kr.bindingHints && kr.bindingHints.length > 0) {
                      out.push("- Binding hints:");
                      for (const h of kr.bindingHints) out.push(`  - ${h}`);
                    }
                  }

                  const origHlslPath = ctx.origHlslByKey.get(`${kernel}:${tag}`);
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
      }

      server.registerTool(
        "read_shader_include",
        {
          description:
            "Read a Unity built-in CGIncludes file (e.g. 'UnityStandardCore.cginc', 'UnityStandardShadow.cginc', 'UnityCG.cginc', 'HLSLSupport.cginc') or Unity RP/package shader library include (e.g. 'Packages/com.unity.postprocessing/PostProcessing/Shaders/StdLib.hlsl'). Read-only and restricted to Unity engine/package headers.",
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
