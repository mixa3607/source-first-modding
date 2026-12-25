import { join } from "@std/path";
import { generateComputeScaffold } from "./compute_scaffold.ts";
import type { CSharpShaderRefIndex } from "./context.ts";
import { compactLineDiff } from "./diff.ts";
import {
  type ComputeContract,
  type ComputeContractKernel,
  computeExtractMetaSchema,
  type ComputeKernelParams,
  type PreparedComputeBundle,
} from "./types.ts";

async function readTextOrNull(path: string): Promise<string | null> {
  try {
    return await Deno.readTextFile(path);
  } catch (error) {
    if (error instanceof Deno.errors.NotFound) return null;
    throw error;
  }
}

function toStageParamsJson(p: ComputeKernelParams): Record<string, unknown> {
  return {
    cbBindings: p.cbBindings.map((b) => ({ name: b.name, cbSlot: b.cbSlot })),
    constantBuffers: p.constantBuffers.map((cb) => ({
      name: cb.name,
      size: cb.size,
      fields: cb.fields.map((f) => ({
        name: f.name,
        offset: f.offset,
        rows: f.rows,
        cols: f.cols,
        arraySize: f.arraySize,
        type: f.type,
        ...(f.reg ? { reg: f.reg } : {}),
      })),
      matrices: cb.matrices.map((m) => ({
        name: m.name,
        offset: m.offset,
        rows: m.rows,
        cols: m.cols,
        arraySize: m.arraySize,
        type: m.type,
        ...(m.reg ? { reg: m.reg } : {}),
      })),
    })),
    textures: p.textures.map((t) => ({ name: t.name, tSlot: t.bindPoint, sSlot: t.samplerBindPoint })),
    buffers: p.inBuffers.map((b) => ({ name: b.name, slot: b.bindPoint })),
    uavs: p.outBuffers.map((u) => ({ name: u.name, slot: u.bindPoint })),
  };
}

function lookupComputeCSharpUsages(
  refIndex: CSharpShaderRefIndex | undefined,
  computeName: string,
  kernelNames: string[],
  resourceNames: string[],
): string[] {
  if (!refIndex || refIndex.size === 0) return [];
  const keys = [computeName, ...kernelNames, ...resourceNames].filter((s) => s.length > 0);
  const hits: string[] = [];
  const seen = new Set<string>();
  for (const key of keys) {
    const entries = refIndex.get(key);
    if (!entries) continue;
    for (const line of entries) {
      if (!seen.has(line)) {
        seen.add(line);
        hits.push(line);
        if (hits.length >= 25) return hits;
      }
    }
  }
  return hits;
}

export async function prepareComputeBundle(options: {
  extractedComputeDir: string;
  slug: string;
  csRefIndex?: CSharpShaderRefIndex;
  previousComputeText?: string | null;
}): Promise<PreparedComputeBundle> {
  const metaPath = join(options.extractedComputeDir, "meta.json");
  const meta = computeExtractMetaSchema.parse(JSON.parse(await Deno.readTextFile(metaPath)));
  const scaffoldText = generateComputeScaffold(meta);

  const contractKernels: ComputeContractKernel[] = [];
  const origHlslByKey = new Map<string, string>();
  const kernelIndexByName = new Map<string, number>();
  const kernelSections: string[] = [];
  const resourceNames = new Set<string>();

  let firstKernelRef: { name: string; hlsl: string } | null = null;

  for (const kernel of meta.kernels) {
    kernelIndexByName.set(kernel.name, kernel.index);
    const sec: string[] = [
      `## Kernel ${kernel.index}: \`${kernel.name}\``,
    ];
    if (kernel.globalKeywords.length > 0) {
      sec.push(`- Global keywords: ${kernel.globalKeywords.map((k) => `\`${k}\``).join(", ")}`);
    }
    if (kernel.localKeywords.length > 0) {
      sec.push(`- Local keywords: ${kernel.localKeywords.map((k) => `\`${k}\``).join(", ")}`);
    }

    const baseVariant = kernel.variants.find((v) => v.tag === "base") ?? kernel.variants[0];
    let kernelBaseHlsl: string | null = null;

    for (const v of kernel.variants) {
      for (const b of v.params.inBuffers) resourceNames.add(b.name);
      for (const u of v.params.outBuffers) resourceNames.add(u.name);
      for (const t of v.params.textures) resourceNames.add(t.name);
      for (const cb of v.params.constantBuffers) {
        for (const f of cb.fields) resourceNames.add(f.name);
      }

      if (!v.dxbcFile) continue;
      const dxbcAbs = join(options.extractedComputeDir, v.dxbcFile);
      contractKernels.push({
        name: kernel.name,
        tag: v.tag,
        keywords: v.keywords,
        csDxbc: dxbcAbs,
        csParams: toStageParamsJson(v.params),
      });

      if (v.hlslFile) {
        origHlslByKey.set(`${kernel.name}:${v.tag}`, join(options.extractedComputeDir, v.hlslFile));
      }
    }

    if (baseVariant && baseVariant.hlslFile) {
      const [tx = 1, ty = 1, tz = 1] = baseVariant.threadGroupSize;
      kernelBaseHlsl = await readTextOrNull(join(options.extractedComputeDir, baseVariant.hlslFile));
      if (kernelBaseHlsl === null) {
        sec.push(
          `\n### \`${kernel.name}\` — \`${baseVariant.tag}\` (\`[numthreads(${tx}, ${ty}, ${tz})]\`, keywords: ${
            JSON.stringify(baseVariant.keywords)
          })`,
          "_3Dmigoto decompilation unavailable for this kernel._",
        );
      } else if (!firstKernelRef) {
        firstKernelRef = { name: kernel.name, hlsl: kernelBaseHlsl };
        sec.push(
          `\n### \`${kernel.name}\` — \`${baseVariant.tag}\` (\`[numthreads(${tx}, ${ty}, ${tz})]\`, \`${baseVariant.hlslFile}\`, keywords: ${
            JSON.stringify(baseVariant.keywords)
          })`,
        );
        sec.push(`\`\`\`hlsl\n${kernelBaseHlsl.trimEnd()}\n\`\`\``);
      } else {
        const crossDiff = compactLineDiff(firstKernelRef.hlsl, kernelBaseHlsl);
        if (crossDiff.length < kernelBaseHlsl.length * 0.55) {
          sec.push(
            `\n### \`${kernel.name}\` — \`${baseVariant.tag}\` diff vs \`${firstKernelRef.name}\` (\`[numthreads(${tx}, ${ty}, ${tz})]\`, \`${baseVariant.hlslFile}\`)`,
          );
          sec.push(`\`\`\`diff\n${crossDiff}\n\`\`\``);
        } else {
          sec.push(
            `\n### \`${kernel.name}\` — \`${baseVariant.tag}\` (\`[numthreads(${tx}, ${ty}, ${tz})]\`, \`${baseVariant.hlslFile}\`, keywords: ${
              JSON.stringify(baseVariant.keywords)
            })`,
          );
          sec.push(`\`\`\`hlsl\n${kernelBaseHlsl.trimEnd()}\n\`\`\``);
        }
      }

      for (const v of kernel.variants) {
        if (v === baseVariant || !v.hlslFile) continue;
        const varHlsl = await readTextOrNull(join(options.extractedComputeDir, v.hlslFile));
        if (varHlsl === null) {
          sec.push(
            `\n### \`${kernel.name}\` variant diff — \`${v.tag}\` (keywords: ${JSON.stringify(v.keywords)})`,
            "_3Dmigoto decompilation unavailable for this variant._",
          );
          continue;
        }
        if (kernelBaseHlsl !== null) {
          const diff = compactLineDiff(kernelBaseHlsl, varHlsl);
          sec.push(`\n### \`${kernel.name}\` variant diff — \`${v.tag}\` (keywords: ${JSON.stringify(v.keywords)})`);
          sec.push(`\`\`\`diff\n${diff}\n\`\`\``);
        } else {
          sec.push(`\n### \`${kernel.name}\` variant — \`${v.tag}\` (keywords: ${JSON.stringify(v.keywords)})`);
          sec.push(`\`\`\`hlsl\n${varHlsl.trimEnd()}\n\`\`\``);
        }
      }
    }

    kernelSections.push(sec.join("\n"));
  }

  const csUsages = lookupComputeCSharpUsages(
    options.csRefIndex,
    meta.name,
    meta.kernels.map((k) => k.name),
    [...resourceNames],
  );

  const contextMarkdown = [
    `# Compute Shader Recovery Context: \`${meta.name}\``,
    "",
    `- **Asset Path**: \`${meta.assetPath ?? "(unknown)"}\``,
    `- **Kernels (${meta.kernels.length})**: ${meta.kernels.map((k) => `\`${k.name}\``).join(", ")}`,
    ...(csUsages.length > 0
      ? ["", "## C# References (`extracted/polished-cs/output/`)", "", "```", ...csUsages, "```"]
      : []),
    ...(options.previousComputeText
      ? [
        "",
        "## Previous Version Reconstructed Compute Shader (stale baseline before game update)",
        "",
        "Use this as a reference for naming/structure, but update everything to match the new scaffold and DXBC below.",
        "",
        "```hlsl",
        options.previousComputeText.trimEnd(),
        "```",
      ]
      : []),
    "",
    "## Deterministic Compute Shader Scaffold (`candidate.compute`)",
    "",
    "```hlsl",
    scaffoldText.trimEnd(),
    "```",
    "",
    ...kernelSections,
    "",
  ].join("\n");

  const contract: ComputeContract = {
    name: meta.name,
    kernels: contractKernels,
  };

  return {
    kind: "compute",
    shaderName: meta.name,
    slug: options.slug,
    architecture: "compute-shader",
    sourceSha256: meta.sourceSha256,
    guid: meta.guid ?? null,
    assetPath: meta.assetPath ?? null,
    scaffoldText,
    contextMarkdown,
    contract,
    contractVariantCount: contractKernels.length,
    origHlslByKey,
    kernelIndexByName,
  };
}
