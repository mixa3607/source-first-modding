import { assertEquals, assertStringIncludes } from "@std/assert";
import { classifyArchitecture } from "../classifier.ts";
import { compactLineDiff } from "../diff.ts";
import { formatProperty } from "../scaffold.ts";
import type { ShaderExtractMeta } from "../types.ts";

Deno.test("formatProperty preserves flags, attributes, and ranges", () => {
  assertEquals(
    formatProperty({
      name: "_Pixelation",
      desc: "Pixelation",
      type: 3,
      flags: 0,
      def: [0.01, 0.001, 0.1, 0],
    }),
    '        _Pixelation ("Pixelation", Range(0.001, 0.1)) = 0.01',
  );
  assertEquals(
    formatProperty({
      name: "_UseUIAlphaClip",
      desc: "Use Alpha Clip",
      type: 2,
      flags: 0,
      def: [0, 0, 0, 0],
      attributes: ["Toggle(UNITY_UI_ALPHACLIP)"],
    }),
    '        [Toggle(UNITY_UI_ALPHACLIP)] _UseUIAlphaClip ("Use Alpha Clip", Float) = 0',
  );
  assertEquals(
    formatProperty({
      name: "_MainTex",
      desc: "Base",
      type: 4,
      flags: 2 | 4,
      def: [0, 0, 0, 0],
      defTex: { m_DefaultName: "white", m_TexDim: 2 },
      attributes: ["Scale"],
    }),
    '        [PerRendererData] [NoScaleOffset] [Scale] _MainTex ("Base", 2D) = "white" {}',
  );
});

Deno.test("classifyArchitecture detects Surface Shader, Standard fork, GrabPass, UI, and known OSS", () => {
  const baseMeta = (overrides: Partial<ShaderExtractMeta>): ShaderExtractMeta => ({
    name: "Custom/Test",
    fallback: "",
    props: [],
    passes: [],
    ...overrides,
  });

  assertEquals(
    classifyArchitecture(baseMeta({ customEditor: "UnityChan.UTS2GUI" })).kind,
    "known-oss",
  );
  assertEquals(
    classifyArchitecture(baseMeta({
      passes: [
        {
          index: 0,
          name: "FORWARD",
          type: 0,
          tags: { LIGHTMODE: "FORWARDBASE" },
          keywords: [],
          coOccurringKeywords: [],
          vpCount: 1,
          fpCount: 1,
          variants: [],
        },
        {
          index: 1,
          name: "DEFERRED",
          type: 0,
          tags: { LIGHTMODE: "DEFERRED" },
          keywords: [],
          coOccurringKeywords: [],
          vpCount: 1,
          fpCount: 1,
          variants: [],
        },
      ],
    })).kind,
    "surface-shader-candidate",
  );
  assertEquals(
    classifyArchitecture(baseMeta({
      passes: [
        {
          index: 0,
          name: "FORWARD",
          type: 0,
          tags: { LIGHTMODE: "FORWARDBASE" },
          keywords: ["_GLOSSYREFLECTIONS_OFF", "_SPECULARHIGHLIGHTS_OFF"],
          coOccurringKeywords: [],
          vpCount: 1,
          fpCount: 1,
          variants: [],
        },
        {
          index: 1,
          name: "FORWARD_DELTA",
          type: 0,
          tags: { LIGHTMODE: "FORWARDADD" },
          keywords: [],
          coOccurringKeywords: [],
          vpCount: 1,
          fpCount: 1,
          variants: [],
        },
      ],
    })).kind,
    "standard-core-fork",
  );
  assertEquals(
    classifyArchitecture(baseMeta({
      passes: [
        {
          index: 0,
          name: "",
          type: 2,
          keywords: [],
          coOccurringKeywords: [],
          vpCount: 0,
          fpCount: 0,
          variants: [],
        },
      ],
    })).kind,
    "grabpass-fx",
  );
  // Custom 2-pass lit HLSL (ForwardBase + ForwardAdd without Deferred/Meta/ShadowCaster+GI) must stay custom-hlsl.
  assertEquals(
    classifyArchitecture(baseMeta({
      passes: [
        {
          index: 0,
          name: "BASE",
          type: 0,
          tags: { LIGHTMODE: "FORWARDBASE" },
          keywords: [],
          coOccurringKeywords: [],
          vpCount: 1,
          fpCount: 1,
          variants: [],
        },
        {
          index: 1,
          name: "ADD",
          type: 0,
          tags: { LIGHTMODE: "FORWARDADD" },
          keywords: [],
          coOccurringKeywords: [],
          vpCount: 1,
          fpCount: 1,
          variants: [],
        },
      ],
    })).kind,
    "custom-hlsl",
  );
});

Deno.test("compactLineDiff isolates added lines and detects identical HLSL", () => {
  const base = "// ---- Created with 3Dmigoto\nvoid main() {\n  r0 = a;\n  o0 = r0;\n}\n";
  const variant = "// ---- Created with 3Dmigoto\nvoid main() {\n  r0 = a;\n  r0 *= _Fog;\n  o0 = r0;\n}\n";
  const diff = compactLineDiff(base, variant);
  assertStringIncludes(diff, "+   r0 *= _Fog;");
  assertEquals(compactLineDiff(base, base), "(identical to base)");
});
