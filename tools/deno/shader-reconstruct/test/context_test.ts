import { assertEquals, assertStringIncludes } from "@std/assert";
import { join } from "@std/path";
import { classifyArchitecture } from "../classifier.ts";
import { prepareComputeBundle } from "../compute_context.ts";
import { generateComputeScaffold } from "../compute_scaffold.ts";
import { buildPassContractState } from "../context.ts";
import { compactLineDiff } from "../diff.ts";
import { formatProperty } from "../scaffold.ts";
import { formatCheckReport, formatComputeCheckReport } from "../sfm_shader.ts";
import type { ComputeExtractMeta, ShaderExtractMeta, ShaderPassMeta } from "../types.ts";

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

Deno.test("classifyArchitecture detects unity_NHxRoughness BRDF3 signal", () => {
  const arch = classifyArchitecture({
    name: "Custom/Brdf3",
    fallback: "",
    props: [],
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
        variants: [
          {
            stage: "ps",
            tag: "base",
            blobIndex: 0,
            globalKeywords: [],
            localKeywords: [],
            customKeywords: [],
            dxbcFile: "p0_ps_base.dxbc",
            hlslFile: "p0_ps_base.annotated.hlsl",
            dxbcBytes: 100,
            params: {
              textures: [{ name: "unity_NHxRoughness", tSlot: 0, sSlot: 0 }],
            },
          },
        ],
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
  });
  assertEquals(arch.kind, "surface-shader-candidate");
  assertStringIncludes(arch.notes.join("\n"), "unity_NHxRoughness");
  assertStringIncludes(arch.notes.join("\n"), "BRDF3");
});

Deno.test("formatCheckReport distinguishes COMPILE FAIL, caps error lists, and guards silent empty errors", () => {
  const manyErrors = Array.from({ length: 30 }, (_, i) => `L${i + 1}: syntax error`);
  const text = formatCheckReport({
    shader: "Custom/Test",
    passed: false,
    elapsedMs: 10,
    globalErrors: [],
    variants: [
      {
        pass: 0,
        tag: "base",
        keywords: [],
        passed: false,
        vsCompileOk: false,
        psCompileOk: true,
        vsDxbcBytes: 0,
        psDxbcBytes: 100,
        errors: manyErrors,
      },
      {
        pass: 1,
        tag: "base",
        keywords: [],
        passed: false,
        vsCompileOk: true,
        psCompileOk: false,
        vsDxbcBytes: 100,
        psDxbcBytes: 0,
        errors: [],
      },
    ],
  });
  assertStringIncludes(text, "[COMPILE FAIL] p0 base");
  assertStringIncludes(text, "(+5 more errors)");
  assertStringIncludes(text, "[INTERNAL] stage compile failed without error text");
});

Deno.test("generateComputeScaffold and formatComputeCheckReport handle kernels, CBUFFERs, and builtin samplers", () => {
  const meta: ComputeExtractMeta = {
    name: "ExposureHistogram",
    slug: "ExposureHistogram",
    guid: "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa",
    assetPath: "Assets/ComputeShader/ExposureHistogram.asset",
    sourceSha256: "abc",
    kernels: [
      {
        index: 0,
        name: "KEyeHistogram",
        globalKeywords: [],
        localKeywords: [],
        dynamicKeywords: [],
        variants: [
          {
            tag: "base",
            keywords: [],
            threadGroupSize: [16, 16, 1],
            requirements: 16385,
            dxbcFile: "k0_KEyeHistogram_base.dxbc",
            hlslFile: "k0_KEyeHistogram_base.annotated.hlsl",
            dxbcBytes: 400,
            params: {
              cbBindings: [{ name: "Params", cbSlot: 0 }],
              constantBuffers: [
                {
                  name: "Params",
                  size: 16,
                  fields: [{ name: "_ScaleOffsetRes", offset: 0, rows: 1, cols: 4, arraySize: 0, type: 0 }],
                  matrices: [],
                },
              ],
              textures: [{ name: "_Source", bindPoint: 0, samplerBindPoint: -1, texDimension: 2 }],
              builtinSamplers: [{ sampler: 85, bindPoint: 0, name: "sampler_LinearClamp" }],
              inBuffers: [],
              outBuffers: [{ name: "_HistogramBuffer", bindPoint: 0, samplerBindPoint: -1, texDimension: -1 }],
            },
          },
        ],
      },
    ],
  };

  const scaffold = generateComputeScaffold(meta);
  assertStringIncludes(scaffold, "#pragma kernel KEyeHistogram");
  assertStringIncludes(scaffold, "CBUFFER_START(Params)");
  assertStringIncludes(scaffold, "float4 _ScaleOffsetRes;");
  assertStringIncludes(scaffold, "SamplerState sampler_LinearClamp;");
  assertStringIncludes(scaffold, "RWStructuredBuffer<uint> _HistogramBuffer;");
  assertStringIncludes(scaffold, "[numthreads(16, 16, 1)]");

  const reportText = formatComputeCheckReport({
    shader: "ExposureHistogram",
    passed: false,
    elapsedMs: 12,
    globalErrors: [],
    kernels: [
      {
        kernel: "KEyeHistogram",
        tag: "base",
        keywords: [],
        passed: false,
        csCompileOk: false,
        csDxbcBytes: 0,
        origCsDxbcBytes: 400,
        errors: [],
      },
    ],
  });
  assertStringIncludes(reportText, "[COMPILE FAIL] KEyeHistogram (base)");
  assertStringIncludes(reportText, "[INTERNAL] compute compile failed without error text");
});

Deno.test("buildPassContractState converts literal and dynamic m_State values faithfully", () => {
  const pass: ShaderPassMeta = {
    index: 0,
    name: "Default",
    cull: { m_Name: "<noninit>", m_Value: 0 },
    zWrite: { m_Name: "_ZWrite", m_Value: 0 },
    zTest: { m_Name: "<noninit>", m_Value: 0 },
    rtBlend0: {
      m_SourceBlend: { m_Name: "<noninit>", m_Value: 5 },
      m_DestinationBlend: { m_Name: "<noninit>", m_Value: 10 },
      m_SourceBlendAlpha: { m_Name: "<noninit>", m_Value: 5 },
      m_DestinationBlendAlpha: { m_Name: "<noninit>", m_Value: 10 },
      m_BlendOp: { m_Name: "<noninit>", m_Value: 0 },
      m_BlendOpAlpha: { m_Name: "<noninit>", m_Value: 0 },
      m_ColMask: { m_Name: "_ColorMask", m_Value: 15 },
    },
    offsetFactor: { m_Name: "<noninit>", m_Value: -1 },
    offsetUnits: { m_Name: "<noninit>", m_Value: -1 },
    alphaToMask: { m_Name: "<noninit>", m_Value: 0 },
    stencilRef: { m_Name: "_Stencil", m_Value: 0 },
    stencilReadMask: { m_Name: "<noninit>", m_Value: 255 },
    stencilWriteMask: { m_Name: "<noninit>", m_Value: 255 },
    stencilOp: {
      m_Comp: { m_Name: "_StencilComp", m_Value: 8 },
      m_Pass: { m_Name: "<noninit>", m_Value: 2 },
      m_Fail: { m_Name: "<noninit>", m_Value: 0 },
      m_ZFail: { m_Name: "<noninit>", m_Value: 0 },
    },
    keywords: [],
    coOccurringKeywords: [],
    vpCount: 0,
    fpCount: 0,
    variants: [],
  };

  assertEquals(buildPassContractState(pass), {
    cull: { val: 0 },
    zWrite: { val: 0, name: "_ZWrite" },
    zTest: { val: 0 },
    blend: {
      srcBlend: { val: 5 },
      destBlend: { val: 10 },
      srcBlendAlpha: { val: 5 },
      destBlendAlpha: { val: 10 },
      blendOp: { val: 0 },
      blendOpAlpha: { val: 0 },
      colorMask: { val: 15, name: "_ColorMask" },
    },
    offsetFactor: { val: -1 },
    offsetUnits: { val: -1 },
    alphaToMask: { val: 0 },
    stencil: {
      ref: { val: 0, name: "_Stencil" },
      readMask: { val: 255 },
      writeMask: { val: 255 },
      comp: { val: 8, name: "_StencilComp" },
      pass: { val: 2 },
      fail: { val: 0 },
      zFail: { val: 0 },
    },
  });
});

Deno.test("compute scaffold and contract preserve Unity ShaderParamType codes", async () => {
  const tmpDir = await Deno.makeTempDir({ prefix: "sfm-compute-type-" });
  try {
    const meta = {
      name: "TypedCompute",
      slug: "TypedCompute",
      guid: "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb",
      assetPath: "Assets/ComputeShader/TypedCompute.asset",
      sourceSha256: "def",
      kernels: [
        {
          index: 0,
          name: "CSMain",
          globalKeywords: [],
          localKeywords: [],
          dynamicKeywords: [],
          variants: [
            {
              tag: "base",
              keywords: [],
              threadGroupSize: [8, 8, 1],
              requirements: 16385,
              dxbcFile: "k0_CSMain_base.dxbc",
              hlslFile: "k0_CSMain_base.annotated.hlsl",
              dxbcBytes: 128,
              params: {
                cbBindings: [{ name: "$Globals", cbSlot: 0 }],
                constantBuffers: [
                  {
                    name: "$Globals",
                    size: 96,
                    fields: [
                      { name: "_Gain", offset: 0, rows: 1, cols: 1, arraySize: 0, type: 0 },
                      { name: "_Count", offset: 4, rows: 1, cols: 1, arraySize: 0, type: 1 },
                      { name: "_Flag", offset: 8, rows: 1, cols: 1, arraySize: 0, type: 2 },
                      { name: "_HalfVal", offset: 12, rows: 1, cols: 2, arraySize: 0, type: 3 },
                      { name: "_ShortVal", offset: 20, rows: 1, cols: 1, arraySize: 0, type: 4 },
                      { name: "_Mask", offset: 24, rows: 1, cols: 1, arraySize: 0, type: 5 },
                    ],
                    matrices: [],
                  },
                ],
                textures: [],
                builtinSamplers: [],
                inBuffers: [],
                outBuffers: [],
              },
            },
          ],
        },
      ],
    };

    await Deno.writeTextFile(join(tmpDir, "meta.json"), JSON.stringify(meta));
    const bundle = await prepareComputeBundle({ extractedComputeDir: tmpDir, slug: "TypedCompute" });

    assertStringIncludes(bundle.scaffoldText, "float _Gain;");
    assertStringIncludes(bundle.scaffoldText, "int _Count;");
    assertStringIncludes(bundle.scaffoldText, "bool _Flag;");
    assertStringIncludes(bundle.scaffoldText, "half2 _HalfVal;");
    assertStringIncludes(bundle.scaffoldText, "min16int _ShortVal;");
    assertStringIncludes(bundle.scaffoldText, "uint _Mask;");

    const csParams = bundle.contract.kernels[0].csParams as {
      constantBuffers: Array<{ fields: Array<{ name: string; type?: number }> }>;
    };
    const typesByName = Object.fromEntries(csParams.constantBuffers[0].fields.map((f) => [f.name, f.type]));
    assertEquals(typesByName, {
      _Gain: 0,
      _Count: 1,
      _Flag: 2,
      _HalfVal: 3,
      _ShortVal: 4,
      _Mask: 5,
    });
  } finally {
    await Deno.remove(tmpDir, { recursive: true });
  }
});
