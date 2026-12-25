import type { SerializedFloatValue, ShaderPassMeta, ShaderPropertyMeta, ShaderVariantMeta } from "./types.ts";

const CULL_MAP: Record<number, string> = { 0: "Off", 1: "Front", 2: "Back" };
const ZTEST_MAP: Record<number, string> = {
  0: "Off",
  1: "Never",
  2: "Less",
  3: "Equal",
  4: "LEqual",
  5: "Greater",
  6: "NotEqual",
  7: "GEqual",
  8: "Always",
};
const BLEND_FACTOR: Record<number, string> = {
  0: "Zero",
  1: "One",
  2: "DstColor",
  3: "SrcColor",
  4: "OneMinusDstColor",
  5: "SrcAlpha",
  6: "OneMinusSrcColor",
  7: "DstAlpha",
  8: "OneMinusDstAlpha",
  9: "SrcAlphaSaturate",
  10: "OneMinusSrcAlpha",
};
const BLEND_OP: Record<number, string> = { 0: "Add", 1: "Sub", 2: "RevSub", 3: "Min", 4: "Max" };
const STENCIL_COMP: Record<number, string> = {
  0: "Disabled",
  1: "Never",
  2: "Less",
  3: "Equal",
  4: "LEqual",
  5: "Greater",
  6: "NotEqual",
  7: "GEqual",
  8: "Always",
};
const STENCIL_OP: Record<number, string> = {
  0: "Keep",
  1: "Zero",
  2: "Replace",
  3: "IncrSat",
  4: "DecrSat",
  5: "Invert",
  6: "IncrWrap",
  7: "DecrWrap",
};

function isDynamic(v?: SerializedFloatValue | null): string | null {
  if (!v?.m_Name || v.m_Name === "<noninit>") return null;
  return `[${v.m_Name}]`;
}

function numVal(v?: SerializedFloatValue | null, def = 0): number {
  return v?.m_Value ?? def;
}

function formatNum(n: number): string {
  if (Object.is(n, -0)) return "0";
  return Number.isInteger(n) ? String(n) : String(Number(n.toPrecision(6)));
}

function formatPropFlags(flags: number, attrs: string[]): string {
  const parts: string[] = [];
  if (flags & 1) parts.push("[HideInInspector]");
  if (flags & 2) parts.push("[PerRendererData]");
  if (flags & 4) parts.push("[NoScaleOffset]");
  if (flags & 8) parts.push("[Normal]");
  if (flags & 16) parts.push("[HDR]");
  if (flags & 32) parts.push("[Gamma]");
  for (const a of attrs) {
    const tag = `[${a}]`;
    if (a && !parts.includes(tag)) parts.push(tag);
  }
  return parts.length > 0 ? `${parts.join(" ")} ` : "";
}

export function formatProperty(p: ShaderPropertyMeta): string {
  const desc = p.desc.replaceAll('"', '\\"');
  const attrs = p.attributes ?? [];
  const [d0 = 0, d1 = 0, d2 = 0, d3 = 0] = p.def;
  const prefix = formatPropFlags(p.flags, attrs);

  if (p.type === 0) {
    return `        ${prefix}${p.name} ("${desc}", Color) = (${formatNum(d0)}, ${formatNum(d1)}, ${formatNum(d2)}, ${
      formatNum(d3)
    })`;
  }
  if (p.type === 1) {
    return `        ${prefix}${p.name} ("${desc}", Vector) = (${formatNum(d0)}, ${formatNum(d1)}, ${formatNum(d2)}, ${
      formatNum(d3)
    })`;
  }
  if (p.type === 2) return `        ${prefix}${p.name} ("${desc}", Float) = ${formatNum(d0)}`;
  if (p.type === 3) {
    return `        ${prefix}${p.name} ("${desc}", Range(${formatNum(d1)}, ${formatNum(d2)})) = ${formatNum(d0)}`;
  }
  if (p.type === 4) {
    const texName = p.defTex?.m_DefaultName || "white";
    const dim = p.defTex?.m_TexDim ?? 2;
    const dimName = dim === 3 ? "3D" : dim === 4 ? "Cube" : dim === 5 ? "2DArray" : "2D";
    return `        ${prefix}${p.name} ("${desc}", ${dimName}) = "${texName}" {}`;
  }
  if (p.type === 5) return `        ${prefix}${p.name} ("${desc}", Integer) = ${Math.round(d0)}`;
  return `        ${prefix}${p.name} ("${desc}", Float) = ${formatNum(d0)}`;
}

export function formatTags(tags?: Record<string, string> | null): string | null {
  if (!tags) return null;
  const entries = Object.entries(tags);
  if (entries.length === 0) return null;
  const canonicalKey = (k: string) => {
    const u = k.toUpperCase();
    if (u === "QUEUE") return "Queue";
    if (u === "LIGHTMODE") return "LightMode";
    if (u === "IGNOREPROJECTOR") return "IgnoreProjector";
    if (u === "RENDERTYPE") return "RenderType";
    return k;
  };
  const canonicalVal = (k: string, v: string) => {
    if (k.toUpperCase() === "LIGHTMODE") {
      const m: Record<string, string> = {
        FORWARDBASE: "ForwardBase",
        FORWARDADD: "ForwardAdd",
        SHADOWCASTER: "ShadowCaster",
        DEFERRED: "Deferred",
        META: "Meta",
        ALWAYS: "Always",
        VERTEX: "Vertex",
      };
      return m[v.toUpperCase()] ?? v;
    }
    if (v === "true") return "True";
    if (v === "false") return "False";
    return v;
  };
  return `Tags { ${entries.map(([k, v]) => `"${canonicalKey(k)}" = "${canonicalVal(k, v)}"`).join(" ")} }`;
}

function formatColorMask(v?: SerializedFloatValue | null): string | null {
  const dyn = isDynamic(v);
  if (dyn) return `ColorMask ${dyn}`;
  const mask = Math.round(numVal(v, 15));
  if (mask === 15) return null;
  if (mask === 0) return "ColorMask 0";
  let s = "";
  if (mask & 8) s += "R";
  if (mask & 4) s += "G";
  if (mask & 2) s += "B";
  if (mask & 1) s += "A";
  return `ColorMask ${s}`;
}

function formatStencil(pass: ShaderPassMeta, indent: string): string[] {
  const ref = pass.stencilRef;
  const rMask = pass.stencilReadMask;
  const wMask = pass.stencilWriteMask;
  const op = pass.stencilOp ?? {};
  const compVal = Math.round(numVal(op.m_Comp, 8));
  // Unity serializes ReadMask=0 / WriteMask=0 / Comp=0 on unset stencil blocks.
  // Only suppress 0 masks when Comp is also the literal unset sentinel (0).
  const compUnset = isDynamic(op.m_Comp) === null && compVal === 0;
  const rMaskVal = Math.round(numVal(rMask, 255));
  const wMaskVal = Math.round(numVal(wMask, 255));
  const hasRMask = isDynamic(rMask) !== null || (rMaskVal !== 255 && !(compUnset && rMaskVal === 0));
  const hasWMask = isDynamic(wMask) !== null || (wMaskVal !== 255 && !(compUnset && wMaskVal === 0));
  const hasComp = isDynamic(op.m_Comp) !== null || (compVal !== 8 && !compUnset);
  const hasAny = isDynamic(ref) || numVal(ref, 0) !== 0 ||
    hasRMask || hasWMask ||
    hasComp ||
    isDynamic(op.m_Pass) || numVal(op.m_Pass, 0) !== 0 ||
    isDynamic(op.m_Fail) || numVal(op.m_Fail, 0) !== 0 ||
    isDynamic(op.m_ZFail) || numVal(op.m_ZFail, 0) !== 0;
  if (!hasAny) return [];

  const lines = [`${indent}Stencil`, `${indent}{`];
  lines.push(`${indent}    Ref ${isDynamic(ref) ?? String(Math.round(numVal(ref, 0)))}`);
  if (hasRMask) {
    lines.push(`${indent}    ReadMask ${isDynamic(rMask) ?? String(rMaskVal)}`);
  }
  if (hasWMask) {
    lines.push(`${indent}    WriteMask ${isDynamic(wMask) ?? String(wMaskVal)}`);
  }
  if (hasComp) {
    lines.push(
      `${indent}    Comp ${isDynamic(op.m_Comp) ?? (STENCIL_COMP[compVal] ?? "Always")}`,
    );
  }
  if (isDynamic(op.m_Pass) || numVal(op.m_Pass, 0) !== 0) {
    lines.push(`${indent}    Pass ${isDynamic(op.m_Pass) ?? (STENCIL_OP[Math.round(numVal(op.m_Pass, 0))] ?? "Keep")}`);
  }
  if (isDynamic(op.m_Fail) || numVal(op.m_Fail, 0) !== 0) {
    lines.push(`${indent}    Fail ${isDynamic(op.m_Fail) ?? (STENCIL_OP[Math.round(numVal(op.m_Fail, 0))] ?? "Keep")}`);
  }
  if (isDynamic(op.m_ZFail) || numVal(op.m_ZFail, 0) !== 0) {
    lines.push(
      `${indent}    ZFail ${isDynamic(op.m_ZFail) ?? (STENCIL_OP[Math.round(numVal(op.m_ZFail, 0))] ?? "Keep")}`,
    );
  }
  lines.push(`${indent}}`);
  return lines;
}

export function formatRenderState(pass: ShaderPassMeta, indent: string): string[] {
  const lines: string[] = [];
  const cullDyn = isDynamic(pass.cull);
  if (cullDyn) lines.push(`${indent}Cull ${cullDyn}`);
  else if (Math.round(numVal(pass.cull, 2)) !== 2) {
    lines.push(`${indent}Cull ${CULL_MAP[Math.round(numVal(pass.cull, 2))] ?? "Back"}`);
  }

  const zwDyn = isDynamic(pass.zWrite);
  if (zwDyn) lines.push(`${indent}ZWrite ${zwDyn}`);
  else if (Math.round(numVal(pass.zWrite, 1)) === 0) lines.push(`${indent}ZWrite Off`);

  const ztDyn = isDynamic(pass.zTest);
  if (ztDyn) lines.push(`${indent}ZTest ${ztDyn}`);
  else {
    const zt = Math.round(numVal(pass.zTest, 4));
    if (zt !== 4) lines.push(`${indent}ZTest ${ZTEST_MAP[zt] ?? "LEqual"}`);
  }

  const rt0 = pass.rtBlend0 ?? {};
  const src = isDynamic(rt0.m_SourceBlend) ?? (BLEND_FACTOR[Math.round(numVal(rt0.m_SourceBlend, 1))] ?? "One");
  const dst = isDynamic(rt0.m_DestinationBlend) ??
    (BLEND_FACTOR[Math.round(numVal(rt0.m_DestinationBlend, 0))] ?? "Zero");
  const srcA = isDynamic(rt0.m_SourceBlendAlpha) ??
    (BLEND_FACTOR[Math.round(numVal(rt0.m_SourceBlendAlpha, 1))] ?? "One");
  const dstA = isDynamic(rt0.m_DestinationBlendAlpha) ??
    (BLEND_FACTOR[Math.round(numVal(rt0.m_DestinationBlendAlpha, 0))] ?? "Zero");
  if (!(src === "One" && dst === "Zero" && srcA === "One" && dstA === "Zero")) {
    lines.push(
      src === srcA && dst === dstA ? `${indent}Blend ${src} ${dst}` : `${indent}Blend ${src} ${dst}, ${srcA} ${dstA}`,
    );
  }

  const bop = isDynamic(rt0.m_BlendOp) ?? (BLEND_OP[Math.round(numVal(rt0.m_BlendOp, 0))] ?? "Add");
  const bopA = isDynamic(rt0.m_BlendOpAlpha) ?? (BLEND_OP[Math.round(numVal(rt0.m_BlendOpAlpha, 0))] ?? "Add");
  if (bop !== "Add" || bopA !== "Add") {
    lines.push(bop === bopA ? `${indent}BlendOp ${bop}` : `${indent}BlendOp ${bop}, ${bopA}`);
  }

  const cm = formatColorMask(rt0.m_ColMask);
  if (cm) lines.push(`${indent}${cm}`);

  const a2mDyn = isDynamic(pass.alphaToMask);
  if (a2mDyn) lines.push(`${indent}AlphaToMask ${a2mDyn}`);
  else if (Math.round(numVal(pass.alphaToMask, 0)) !== 0) lines.push(`${indent}AlphaToMask On`);

  const offFDyn = isDynamic(pass.offsetFactor);
  const offUDyn = isDynamic(pass.offsetUnits);
  const offF = numVal(pass.offsetFactor, 0);
  const offU = numVal(pass.offsetUnits, 0);
  if (offFDyn || offUDyn || offF !== 0 || offU !== 0) {
    lines.push(`${indent}Offset ${offFDyn ?? formatNum(offF)}, ${offUDyn ?? formatNum(offU)}`);
  }

  lines.push(...formatStencil(pass, indent));
  return lines;
}

const MULTI_COMPILE_LOCAL_MAX_OPTIONAL = 2;

/**
 * Emits pass-scoped custom keyword pragmas without triggering 2^N variant explosions during Unity player builds:
 * - Keywords present in every variant of the pass become single-variant `#pragma multi_compile <KW>`.
 * - Optional keywords use `#pragma multi_compile_local __ <KW>` when <= 2 (cheap and safe for runtime EnableKeyword),
 *   and `#pragma shader_feature_local _ <KW>` when >= 3 (material-driven stripping).
 */
export function formatCustomKeywordPragmas(
  customKws: readonly string[],
  variants: readonly ShaderVariantMeta[],
  indent = "            ",
): string[] {
  const customSet = new Set(customKws);
  const alwaysOn: string[] = [];
  const optional: string[] = [];

  if (variants.length > 0) {
    const counts = new Map<string, number>();
    for (const v of variants) {
      const seen = new Set<string>();
      for (const kw of [...v.globalKeywords, ...v.localKeywords]) {
        if (customSet.has(kw)) seen.add(kw);
      }
      for (const kw of seen) counts.set(kw, (counts.get(kw) ?? 0) + 1);
    }
    for (const kw of customKws) {
      const c = counts.get(kw) ?? 0;
      if (c === 0) continue;
      if (c === variants.length) alwaysOn.push(kw);
      else optional.push(kw);
    }
  } else {
    optional.push(...customKws);
  }

  const lines: string[] = [];
  for (const kw of alwaysOn) lines.push(`${indent}#pragma multi_compile ${kw}`);
  const directive = optional.length <= MULTI_COMPILE_LOCAL_MAX_OPTIONAL
    ? "#pragma multi_compile_local __"
    : "#pragma shader_feature_local _";
  for (const kw of optional) lines.push(`${indent}${directive} ${kw}`);
  return lines;
}
