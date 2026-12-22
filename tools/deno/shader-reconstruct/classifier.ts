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
        ],
      };
    }
    return {
      kind: "surface-shader-candidate",
      notes: [
        `Passes LightModes: ${lightModes.filter(Boolean).join(", ")}`,
        "Likely a Built-in RP Surface Shader (#pragma surface surf Standard|StandardSpecular|Lambert ...) — reconstruct as a concise Surface Shader directly inside SubShader.",
      ],
    };
  }

  if (hasGrabPass) {
    return {
      kind: "grabpass-fx",
      notes: ["Contains GrabPass — use ComputeGrabScreenPos() and _GrabTexture (or named grab texture)."],
    };
  }

  if (meta.name.startsWith("UI/") || subTags.CanUseSpriteAtlas === "true") {
    return {
      kind: "ui-shader",
      notes: ["Unity UI shader — include UnityUI.cginc, handle UNITY_UI_CLIP_RECT & UNITY_UI_ALPHACLIP."],
    };
  }

  return { kind: "custom-hlsl", notes: [] };
}
