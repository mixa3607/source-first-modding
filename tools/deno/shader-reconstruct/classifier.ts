import type { ShaderExtractMeta } from "./types.ts";

const KNOWN_OSS_EDITORS: Record<string, string> = {
  "UnityChan.UTS2GUI": "Unity-Chan Toon Shader 2 (UTS2) — open-source upstream available",
  "lilToon.lilToonInspector": "lilToon — open-source UPM package",
  "TMPro.EditorUtilities.TMP_SDFShaderGUI": "TextMeshPro SDF — built-in UPM package",
};

const STANDARD_CORE_KEYWORDS = new Set([
  "_SPECULARHIGHLIGHTS_OFF",
  "_GLOSSYREFLECTIONS_OFF",
  "_METALLICGLOSSMAP",
  "_SPECGLOSSMAP",
  "_PARALLAXMAP",
  "_DETAIL_MULX2",
  "_SMOOTHNESS_TEXTURE_ALBEDO_CHANNEL_A",
]);

function detectBrdf3Signals(meta: ShaderExtractMeta): { usesBrdf3: boolean; omitsSpecCube1: boolean } {
  let usesBrdf3 = false;
  let hasSpecCube1OrBoxMax = false;

  for (const pass of meta.passes) {
    for (const v of pass.variants) {
      const params = v.params;
      const textures = Array.isArray(params.textures) ? params.textures : [];
      for (const tex of textures) {
        const rawName = typeof tex === "object" && tex !== null && "name" in tex
          ? (tex as { name?: unknown }).name
          : undefined;
        const name = typeof rawName === "string" ? rawName : "";
        if (name === "unity_NHxRoughness") usesBrdf3 = true;
        if (name === "unity_SpecCube1") hasSpecCube1OrBoxMax = true;
      }

      const cbs = Array.isArray(params.constantBuffers) ? params.constantBuffers : [];
      for (const cb of cbs) {
        if (typeof cb !== "object" || cb === null) continue;
        const fields = Array.isArray((cb as { fields?: unknown }).fields) ? (cb as { fields: unknown[] }).fields : [];
        for (const f of fields) {
          const rawName = typeof f === "object" && f !== null && "name" in f
            ? (f as { name?: unknown }).name
            : undefined;
          const name = typeof rawName === "string" ? rawName : "";
          if (name === "unity_NHxRoughness") usesBrdf3 = true;
          if (name === "unity_SpecCube0_BoxMax" || name === "unity_SpecCube1_BoxMax") {
            hasSpecCube1OrBoxMax = true;
          }
        }
      }
    }
  }

  return { usesBrdf3, omitsSpecCube1: !hasSpecCube1OrBoxMax };
}

export function classifyArchitecture(meta: ShaderExtractMeta): { kind: string; notes: string[] } {
  const customEditor = meta.customEditor ?? "";
  if (customEditor && KNOWN_OSS_EDITORS[customEditor]) {
    return { kind: "known-oss", notes: [KNOWN_OSS_EDITORS[customEditor]] };
  }

  const subTags = meta.subShaderTags ?? {};
  const lightModes = meta.passes.map((p) => (p.tags?.LIGHTMODE ?? p.tags?.LightMode ?? "").toUpperCase());
  const hasGrabPass = meta.passes.some((p) => p.type === 2);
  const allUsePass = meta.passes.length > 0 && meta.passes.every((p) => p.type === 1);

  if (allUsePass) return { kind: "usepass-wrapper", notes: ["UsePass-only wrapper — no HLSL to reconstruct."] };
  if (subTags.ShaderGraphShader === "true" || meta.name.startsWith("Shader Graphs/")) {
    return {
      kind: "shader-graph",
      notes: [
        `BuiltInMaterialType=${subTags.BuiltInMaterialType || "?"}`,
        `Target=${subTags.ShaderGraphTargetId || "?"}`,
      ],
    };
  }

  const brdf3 = detectBrdf3Signals(meta);
  const brdf3Note = brdf3.usesBrdf3
    ? [
      `Original DXBC uses Unity BRDF3 (\`unity_NHxRoughness\`${
        brdf3.omitsSpecCube1 ? ", Tier1/SM2.5-style PBS without `unity_SpecCube1` blending or box projection" : ""
      }). Try \`#pragma target 2.5\` or \`#define UNITY_PBS_USE_BRDF3 1\` / custom \`Lighting*\` calling \`BRDF3_Unity_PBS\` instead of forcing Tier3 BRDF1.`,
    ]
    : [];

  const passNamesUpper = meta.passes.map((p) => p.name.toUpperCase());
  const allPassKeywords = new Set(meta.passes.flatMap((p) => p.keywords));
  const hasStandardCoreSignals = passNamesUpper.includes("FORWARD_DELTA") ||
    [...STANDARD_CORE_KEYWORDS].some((k) => allPassKeywords.has(k));

  const hasSurfaceSignals = lightModes.includes("DEFERRED") ||
    lightModes.includes("META") ||
    (lightModes.includes("FORWARDADD") && lightModes.includes("SHADOWCASTER") &&
      (allPassKeywords.has("LIGHTMAP_ON") || allPassKeywords.has("DIRLIGHTMAP_COMBINED") ||
        allPassKeywords.has("LIGHTPROBE_SH")));

  if (lightModes.includes("FORWARDBASE") && (hasStandardCoreSignals || hasSurfaceSignals)) {
    if (hasStandardCoreSignals) {
      return {
        kind: "standard-core-fork",
        notes: [
          `Passes LightModes: ${lightModes.filter(Boolean).join(", ")} (pass names: ${
            meta.passes.map((p) => p.name || "(unnamed)").join(", ")
          })`,
          "Built-in RP Standard PBR fork (UnityStandardCore.cginc / UnityStandardCoreForward.cginc / UnityStandardShadow.cginc) — NOT a #pragma surface shader.",
          "Use read_shader_include on UnityStandardCore.cginc, UnityStandardInput.cginc, UnityStandardShadow.cginc, or UnityStandardCoreForward.cginc to match exact Standard PBR helpers/structs and layer custom logic cleanly per pass.",
          ...brdf3Note,
        ],
      };
    }
    return {
      kind: "surface-shader-candidate",
      notes: [
        `Passes LightModes: ${lightModes.filter(Boolean).join(", ")}`,
        "Likely a Built-in RP Surface Shader (#pragma surface surf Standard|StandardSpecular|Lambert ...) — reconstruct as a concise Surface Shader directly inside SubShader.",
        ...brdf3Note,
      ],
    };
  }

  if (hasGrabPass) {
    return {
      kind: "grabpass-fx",
      notes: ["Contains GrabPass — use ComputeGrabScreenPos() and _GrabTexture (or named grab texture).", ...brdf3Note],
    };
  }

  if (meta.name.startsWith("UI/") || subTags.CanUseSpriteAtlas === "true") {
    return {
      kind: "ui-shader",
      notes: ["Unity UI shader — include UnityUI.cginc, handle UNITY_UI_CLIP_RECT & UNITY_UI_ALPHACLIP.", ...brdf3Note],
    };
  }

  return { kind: "custom-hlsl", notes: [...brdf3Note] };
}
