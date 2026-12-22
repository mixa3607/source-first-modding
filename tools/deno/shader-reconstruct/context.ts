import { join } from "@std/path";
import { classifyArchitecture } from "./classifier.ts";
import { compactLineDiff } from "./diff.ts";
import { formatCustomKeywordPragmas, formatProperty, formatRenderState, formatTags } from "./scaffold.ts";
import {
  ENGINE_STANDARD_KEYWORDS,
  type PreparedShaderBundle,
  type ShaderContract,
  type ShaderExtractMeta,
  type ShaderVariantMeta,
} from "./types.ts";

function selectCleanVariants(list: ShaderVariantMeta[]): Map<string, ShaderVariantMeta> {
  const picked = new Map<string, ShaderVariantMeta>();
  for (const v of list) {
    const all = [...v.globalKeywords, ...v.localKeywords];
    const custom = all.filter((k) => !ENGINE_STANDARD_KEYWORDS.has(k)).sort();
    const key = custom.length === 0 ? "base" : `feat_${custom.join("__")}`;
    const prev = picked.get(key);
    if (!prev || all.length < prev.globalKeywords.length + prev.localKeywords.length) {
      picked.set(key, v);
    }
  }
  for (
    const extraKw of [
      "_MAIN_LIGHT_SHADOWS",
      "LIGHTMAP_ON",
      "FOG_EXP2",
      "FOG_LINEAR",
      "_ADDITIONAL_LIGHTS",
      "_FORWARD_PLUS",
    ]
  ) {
    const match = list.find((v) => {
      const all = [...v.globalKeywords, ...v.localKeywords];
      return all.includes(extraKw) && all.filter((k) => !ENGINE_STANDARD_KEYWORDS.has(k)).length === 0;
    });
    if (match && ![...picked.values()].some((p) => p.dxbcFile === match.dxbcFile)) {
      picked.set(`kw_${extraKw}`, match);
    }
  }
  return picked;
}

async function findCSharpUsages(polishedCsDir: string, shaderName: string, propNames: string[]): Promise<string[]> {
  try {
    const stat = await Deno.stat(polishedCsDir);
    if (!stat.isDirectory) return [];
  } catch {
    return [];
  }

  const generic = new Set([
    "_MainTex",
    "_Color",
    "_Stencil",
    "_StencilComp",
    "_StencilOp",
    "_StencilReadMask",
    "_StencilWriteMask",
    "_ColorMask",
  ]);
  const interesting = [shaderName, ...propNames.filter((p) => !generic.has(p))].filter((s) => s.length > 0);
  if (interesting.length === 0) return [];
  const pattern = interesting.map((s) => s.replace(/[.*+?^${}()|[\]\\]/g, "\\$&")).join("|");

  const cmd = new Deno.Command("grep", {
    args: ["-rnEI", "--include=*.cs", "-m", "5", "--", pattern, polishedCsDir],
    stdin: "null",
    stdout: "piped",
    stderr: "piped",
  });
  const res = await cmd.output();
  const out = new TextDecoder().decode(res.stdout).trim();
  if (!out) return [];
  return out.split("\n").slice(0, 25).map((l) => l.replace(`${polishedCsDir}/`, ""));
}

async function readAnnotatedHlslOrNull(path: string): Promise<string | null> {
  try {
    return await Deno.readTextFile(path);
  } catch (error) {
    if (error instanceof Deno.errors.NotFound) return null;
    throw error;
  }
}

export async function prepareShaderBundle(options: {
  extractedShaderDir: string;
  slug: string;
  polishedCsDir?: string;
  previousShaderText?: string | null;
}): Promise<PreparedShaderBundle> {
  const metaPath = join(options.extractedShaderDir, "meta.json");
  const meta = JSON.parse(await Deno.readTextFile(metaPath)) as ShaderExtractMeta;
  const arch = classifyArchitecture(meta);
  const customEditor = meta.customEditor ?? "";
  const fallback = meta.fallback;

  const scaffold: string[] = [
    `Shader "${meta.name}"`,
    "{",
    "    Properties",
    "    {",
    ...meta.props.map(formatProperty),
    "    }",
  ];
  if (customEditor) scaffold.push(`    CustomEditor "${customEditor}"`);
  scaffold.push("    SubShader", "    {");
  const ssTagLine = formatTags(meta.subShaderTags);
  if (ssTagLine) scaffold.push(`        ${ssTagLine}`);
  if ((meta.subShaderLod ?? 0) > 0) scaffold.push(`        LOD ${meta.subShaderLod}`);

  const contractPasses: Array<Record<string, unknown>> = [];
  const contextPassSections: string[] = [];
  const firstPassBase = new Map<string, { passIndex: number; hlsl: string }>();
  let totalVariantPairs = 0;

  for (const pass of meta.passes) {
    if (pass.type === 2) {
      const texName = pass.textureName ?? "";
      scaffold.push(texName ? `        GrabPass { "${texName}" }` : "        GrabPass { }");
      contractPasses.push({ index: pass.index, type: "GrabPass", textureName: texName, variants: [] });
      continue;
    }
    if (pass.type === 1) {
      const useName = pass.useName ?? "";
      scaffold.push(`        UsePass "${useName}"`);
      contractPasses.push({ index: pass.index, type: "UsePass", useName, variants: [] });
      continue;
    }

    const customKws = pass.keywords.filter((k) => !ENGINE_STANDARD_KEYWORDS.has(k));
    const engineKws = pass.keywords.filter((k) => ENGINE_STANDARD_KEYWORDS.has(k));
    const vsPicked = selectCleanVariants(pass.variants.filter((v) => v.stage === "vs" && v.dxbcFile));
    const psPicked = selectCleanVariants(pass.variants.filter((v) => v.stage === "ps" && v.dxbcFile));

    const variantPairs: Array<Record<string, unknown>> = [];
    const allTags = new Set([...vsPicked.keys(), ...psPicked.keys()]);
    for (const tag of allTags) {
      const vs: ShaderVariantMeta | undefined = vsPicked.get(tag) ?? vsPicked.get("base") ??
        vsPicked.values().next().value;
      const ps: ShaderVariantMeta | undefined = psPicked.get(tag) ?? psPicked.get("base") ??
        psPicked.values().next().value;
      if (!vs || !ps) continue;
      const kws = [...new Set([...vs.globalKeywords, ...vs.localKeywords, ...ps.globalKeywords, ...ps.localKeywords])]
        .sort();
      variantPairs.push({
        tag,
        keywords: kws,
        vsDxbc: join(options.extractedShaderDir, vs.dxbcFile),
        psDxbc: join(options.extractedShaderDir, ps.dxbcFile),
        vsParams: vs.params,
        psParams: ps.params,
      });
    }
    totalVariantPairs += variantPairs.length;

    scaffold.push("        Pass", "        {");
    if (pass.name) scaffold.push(`            Name "${pass.name}"`);
    const pTagLine = formatTags(pass.tags);
    if (pTagLine) scaffold.push(`            ${pTagLine}`);
    scaffold.push(...formatRenderState(pass, "            "));
    scaffold.push("            CGPROGRAM");
    scaffold.push("            #pragma vertex vert");
    scaffold.push("            #pragma fragment frag");
    if (engineKws.some((k) => k.startsWith("FOG_"))) scaffold.push("            #pragma multi_compile_fog");
    if (engineKws.includes("INSTANCING_ON")) scaffold.push("            #pragma multi_compile_instancing");
    scaffold.push(...formatCustomKeywordPragmas(customKws, pass.variants, "            "));
    scaffold.push('            #include "UnityCG.cginc"');
    scaffold.push("            // TODO: reconstruct vertex & fragment body from context.md");
    scaffold.push("            ENDCG");
    scaffold.push("        }");

    contractPasses.push({
      index: pass.index,
      type: "Normal",
      name: pass.name,
      tags: pass.tags ?? {},
      customKeywords: customKws,
      engineKeywords: engineKws,
      variants: variantPairs,
    });

    const sec: string[] = [
      `## Pass ${pass.index}${pass.name ? ` ("${pass.name}")` : ""} — Tags: \`${JSON.stringify(pass.tags ?? {})}\``,
      `- Custom keywords: ${customKws.length > 0 ? customKws.map((k) => `\`${k}\``).join(", ") : "(none)"}`,
      `- Engine keywords (${engineKws.length}): ${engineKws.slice(0, 12).map((k) => `\`${k}\``).join(", ")}${
        engineKws.length > 12 ? ", ..." : ""
      }`,
    ];

    for (const [stageLabel, picked] of [["VS", vsPicked], ["PS", psPicked]] as const) {
      const baseV: ShaderVariantMeta | undefined = picked.get("base") ?? picked.values().next().value;
      if (!baseV || !baseV.hlslFile) continue;
      const baseHlsl = await readAnnotatedHlslOrNull(join(options.extractedShaderDir, baseV.hlslFile));
      const baseKws = [...baseV.globalKeywords, ...baseV.localKeywords];
      if (baseHlsl === null) {
        sec.push(
          `\n### Pass ${pass.index} ${stageLabel} — \`base\` (\`${baseV.hlslFile}\`, keywords: ${
            JSON.stringify(baseKws)
          })`,
          "_3Dmigoto decompilation unavailable for this variant._",
        );
        continue;
      }
      const refBase = firstPassBase.get(stageLabel);
      if (!refBase) {
        firstPassBase.set(stageLabel, { passIndex: pass.index, hlsl: baseHlsl });
        sec.push(
          `\n### Pass ${pass.index} ${stageLabel} — \`base\` (\`${baseV.hlslFile}\`, keywords: ${
            JSON.stringify(baseKws)
          })`,
        );
        sec.push(`\`\`\`hlsl\n${baseHlsl.trimEnd()}\n\`\`\``);
      } else {
        const crossDiff = compactLineDiff(refBase.hlsl, baseHlsl);
        if (crossDiff.length < baseHlsl.length * 0.55) {
          sec.push(
            `\n### Pass ${pass.index} ${stageLabel} — \`base\` diff vs Pass ${refBase.passIndex} \`base\` (\`${baseV.hlslFile}\`, keywords: ${
              JSON.stringify(baseKws)
            })`,
          );
          sec.push(`\`\`\`diff\n${crossDiff}\n\`\`\``);
        } else {
          sec.push(
            `\n### Pass ${pass.index} ${stageLabel} — \`base\` (\`${baseV.hlslFile}\`, keywords: ${
              JSON.stringify(baseKws)
            })`,
          );
          sec.push(`\`\`\`hlsl\n${baseHlsl.trimEnd()}\n\`\`\``);
        }
      }

      for (const [tag, v] of picked.entries()) {
        if (v.hlslFile === baseV.hlslFile || !v.hlslFile) continue;
        const varHlsl = await readAnnotatedHlslOrNull(join(options.extractedShaderDir, v.hlslFile));
        const vKws = [...v.globalKeywords, ...v.localKeywords];
        if (varHlsl === null) {
          sec.push(
            `\n### Pass ${pass.index} ${stageLabel} diff — \`${tag}\` (keywords: ${JSON.stringify(vKws)})`,
            "_3Dmigoto decompilation unavailable for this variant._",
          );
          continue;
        }
        const diff = compactLineDiff(baseHlsl, varHlsl);
        sec.push(`\n### Pass ${pass.index} ${stageLabel} diff — \`${tag}\` (keywords: ${JSON.stringify(vKws)})`);
        sec.push(`\`\`\`diff\n${diff}\n\`\`\``);
      }
    }
    contextPassSections.push(sec.join("\n"));
  }

  scaffold.push("    }");
  if (fallback) scaffold.push(`    Fallback "${fallback}"`);
  scaffold.push("}");

  const scaffoldText = `${scaffold.join("\n")}\n`;
  const csUsages = options.polishedCsDir
    ? await findCSharpUsages(options.polishedCsDir, meta.name, meta.props.map((p) => p.name))
    : [];

  const contextMarkdown = [
    `# Shader Recovery Context: \`${meta.name}\``,
    "",
    `- **Architecture**: \`${arch.kind}\``,
    ...arch.notes.map((n) => `  - ${n}`),
    `- **Fallback**: ${fallback ? `\`"${fallback}"\`` : "(none)"}`,
    `- **CustomEditor**: ${customEditor ? `\`"${customEditor}"\`` : "(none)"}`,
    ...(csUsages.length > 0
      ? ["", "## C# References (`extracted/polished-cs/output/`)", "", "```", ...csUsages, "```"]
      : []),
    ...(options.previousShaderText
      ? [
        "",
        "## Previous Version Reconstructed Shader (stale baseline before game update)",
        "",
        "Use this as a reference for naming/structure, but update everything to match the new scaffold and DXBC below.",
        "",
        "```hlsl",
        options.previousShaderText.trimEnd(),
        "```",
      ]
      : []),
    "",
    "## Deterministic ShaderLab Scaffold (`candidate.shader`)",
    "",
    "```hlsl",
    scaffoldText.trimEnd(),
    "```",
    "",
    ...contextPassSections,
    "",
  ].join("\n");

  const contract: ShaderContract = {
    name: meta.name,
    slug: options.slug,
    architecture: arch.kind,
    customEditor,
    fallback,
    properties: meta.props.map((p) => ({ name: p.name, type: p.type, def: p.def })),
    passes: contractPasses,
  };

  return {
    shaderName: meta.name,
    slug: options.slug,
    architecture: arch.kind,
    sourceSha256: meta.sourceSha256 ?? "",
    guid: meta.guid ?? null,
    assetPath: meta.assetPath ?? null,
    scaffoldText,
    contextMarkdown,
    contract,
    contractVariantCount: totalVariantPairs,
  };
}
