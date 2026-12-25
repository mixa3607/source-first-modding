import { assertEquals } from "@std/assert";
import { formatCustomKeywordPragmas, formatRenderState, formatTags } from "../scaffold.ts";
import type { ShaderPassMeta, ShaderVariantMeta } from "../types.ts";

Deno.test("formatTags canonicalizes Unity ShaderLab tag keys and LightMode values", () => {
  assertEquals(
    formatTags({ LIGHTMODE: "FORWARDBASE", IGNOREPROJECTOR: "true", QUEUE: "Transparent" }),
    'Tags { "LightMode" = "ForwardBase" "IgnoreProjector" = "True" "Queue" = "Transparent" }',
  );
});

Deno.test("formatRenderState emits dynamic properties, separate alpha blend, color mask, and stencil", () => {
  const pass: ShaderPassMeta = {
    index: 0,
    name: "UI",
    cull: { m_Name: "<noninit>", m_Value: 0 },
    zWrite: { m_Name: "_ZWrite", m_Value: 0 },
    zTest: { m_Name: "<noninit>", m_Value: 8 },
    rtBlend0: {
      m_SourceBlend: { m_Value: 5 }, // SrcAlpha
      m_DestinationBlend: { m_Value: 10 }, // OneMinusSrcAlpha
      m_SourceBlendAlpha: { m_Value: 1 }, // One
      m_DestinationBlendAlpha: { m_Value: 10 }, // OneMinusSrcAlpha
      m_ColMask: { m_Name: "_ColorMask", m_Value: 15 },
    },
    stencilRef: { m_Name: "_Stencil", m_Value: 1 },
    stencilReadMask: { m_Value: 0 }, // dynamic Comp -> ReadMask 0 is explicit and must be emitted
    stencilWriteMask: { m_Value: 0 }, // dynamic Comp -> WriteMask 0 is explicit and must be emitted
    stencilOp: {
      m_Comp: { m_Name: "_StencilComp", m_Value: 8 },
      m_Pass: { m_Value: 2 }, // Replace
    },
    offsetFactor: { m_Name: "_OffsetFactor", m_Value: 0 },
    offsetUnits: { m_Value: -1 },
    keywords: [],
    coOccurringKeywords: [],
    vpCount: 0,
    fpCount: 0,
    variants: [],
  };

  assertEquals(formatRenderState(pass, "  "), [
    "  Cull Off",
    "  ZWrite [_ZWrite]",
    "  ZTest Always",
    "  Blend SrcAlpha OneMinusSrcAlpha, One OneMinusSrcAlpha",
    "  ColorMask [_ColorMask]",
    "  Offset [_OffsetFactor], -1",
    "  Stencil",
    "  {",
    "      Ref [_Stencil]",
    "      ReadMask 0",
    "      WriteMask 0",
    "      Comp [_StencilComp]",
    "      Pass Replace",
    "  }",
  ]);

  // Active stencil with literal non-zero Comp (Equal) and explicit WriteMask 0
  const activeStencilZeroMaskPass: ShaderPassMeta = {
    index: 0,
    name: "StencilReadOnly",
    stencilRef: { m_Name: "<noninit>", m_Value: 1 },
    stencilReadMask: { m_Name: "<noninit>", m_Value: 255 },
    stencilWriteMask: { m_Name: "<noninit>", m_Value: 0 },
    stencilOp: {
      m_Comp: { m_Name: "<noninit>", m_Value: 3 }, // Equal
      m_Pass: { m_Name: "<noninit>", m_Value: 0 }, // Keep
      m_Fail: { m_Name: "<noninit>", m_Value: 0 },
      m_ZFail: { m_Name: "<noninit>", m_Value: 0 },
    },
    keywords: [],
    coOccurringKeywords: [],
    vpCount: 0,
    fpCount: 0,
    variants: [],
  };
  assertEquals(formatRenderState(activeStencilZeroMaskPass, "  "), [
    "  Stencil",
    "  {",
    "      Ref 1",
    "      WriteMask 0",
    "      Comp Equal",
    "  }",
  ]);

  // Unity serialized unset-stencil sentinel (Comp=0, ReadMask=0, WriteMask=0) -> must NOT emit Stencil block
  const unsetStencilSentinelPass: ShaderPassMeta = {
    index: 0,
    name: "UnsetStencil",
    stencilRef: { m_Name: "<noninit>", m_Value: 0 },
    stencilReadMask: { m_Name: "<noninit>", m_Value: 0 },
    stencilWriteMask: { m_Name: "<noninit>", m_Value: 0 },
    stencilOp: {
      m_Comp: { m_Name: "<noninit>", m_Value: 0 },
      m_Pass: { m_Name: "<noninit>", m_Value: 0 },
      m_Fail: { m_Name: "<noninit>", m_Value: 0 },
      m_ZFail: { m_Name: "<noninit>", m_Value: 0 },
    },
    keywords: [],
    coOccurringKeywords: [],
    vpCount: 0,
    fpCount: 0,
    variants: [],
  };
  assertEquals(formatRenderState(unsetStencilSentinelPass, "  "), []);

  // CompareFunction.Disabled (0) explicitly means ZTest Off (not default LEqual)
  const zTestOffPass: ShaderPassMeta = {
    index: 0,
    name: "Default",
    zTest: { m_Name: "<noninit>", m_Value: 0 },
    stencilRef: { m_Name: "<noninit>", m_Value: 0 },
    stencilReadMask: { m_Name: "<noninit>", m_Value: 255 },
    stencilWriteMask: { m_Name: "<noninit>", m_Value: 255 },
    stencilOp: {
      m_Comp: { m_Name: "<noninit>", m_Value: 8 }, // Always (default no-op stencil -> must NOT emit Stencil block)
      m_Pass: { m_Name: "<noninit>", m_Value: 0 },
      m_Fail: { m_Name: "<noninit>", m_Value: 0 },
      m_ZFail: { m_Name: "<noninit>", m_Value: 0 },
    },
    keywords: [],
    coOccurringKeywords: [],
    vpCount: 0,
    fpCount: 0,
    variants: [],
  };
  assertEquals(formatRenderState(zTestOffPass, "  "), ["  ZTest Off"]);
});

Deno.test("formatCustomKeywordPragmas separates always-on pass constants and avoids multi_compile explosions", () => {
  const mkVar = (kws: string[]): ShaderVariantMeta => ({
    stage: "ps",
    tag: "base",
    blobIndex: 0,
    globalKeywords: kws,
    localKeywords: [],
    customKeywords: kws,
    dxbcFile: "",
    hlslFile: "",
    dxbcBytes: 0,
    params: {},
  });

  // Pass with 1 always-on keyword, 1 unused keyword (from another pass), and 3 optional keywords -> shader_feature_local
  assertEquals(
    formatCustomKeywordPragmas(
      ["_ALWAYS", "_OTHER_PASS", "_OPT_A", "_OPT_B", "_OPT_C"],
      [mkVar(["_ALWAYS", "_OPT_A"]), mkVar(["_ALWAYS", "_OPT_B", "_OPT_C"])],
      "  ",
    ),
    [
      "  #pragma multi_compile _ALWAYS",
      "  #pragma shader_feature_local _ _OPT_A",
      "  #pragma shader_feature_local _ _OPT_B",
      "  #pragma shader_feature_local _ _OPT_C",
    ],
  );

  // Pass with <= 2 optional keywords keeps multi_compile_local (safe for runtime EnableKeyword)
  assertEquals(
    formatCustomKeywordPragmas(
      ["BACKGROUND_FILL_NONE", "BACKGROUND_FILL_COLOR"],
      [mkVar(["BACKGROUND_FILL_NONE"]), mkVar(["BACKGROUND_FILL_COLOR"])],
      "  ",
    ),
    [
      "  #pragma multi_compile_local __ BACKGROUND_FILL_NONE",
      "  #pragma multi_compile_local __ BACKGROUND_FILL_COLOR",
    ],
  );
});
