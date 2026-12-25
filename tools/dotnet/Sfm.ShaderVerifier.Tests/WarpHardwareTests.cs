using Sfm.Common.Models;
using Sfm.ShaderVerifier.Validation;
using Sfm.ShaderVerifier.Warp;
using Vortice.D3DCompiler;
using Xunit;

namespace Sfm.ShaderVerifier.Tests;

public sealed class WarpHardwareTests
{
    private static readonly IReadOnlyDictionary<string, ShaderContractProperty> EmptyProps =
        new Dictionary<string, ShaderContractProperty>(StringComparer.Ordinal);

    private const string PassthroughVsHlsl = """
        struct VsIn { float4 pos : POSITION; float2 uv : TEXCOORD0; };
        struct VsOut { float4 pos : SV_POSITION; float2 uv : TEXCOORD0; };
        VsOut main(VsIn v)
        {
            VsOut o;
            o.pos = float4(v.pos.xy * 0.5, 0.5, 1.0);
            o.uv = v.uv;
            return o;
        }
        """;

    [Fact]
    public void SyntheticTexturesSupportTexture2DMSArrayAnd3DWithDynamicTexelSize()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "Direct3D 11 WARP tests require Windows.");

        const string psHlsl = """
            Texture2DMS<float4, 4> _MsaaTex : register(t0);
            Texture2DArray<float4> _ArrTex : register(t1);
            Texture3D<float4> _VolTex : register(t2);
            SamplerState _Samp : register(s0);
            cbuffer Params : register(b0)
            {
                float4 _ArrTex_TexelSize;
                float4 _VolTex_TexelSize;
            };
            float4 main(float4 pos : SV_POSITION, float2 uv : TEXCOORD0) : SV_Target
            {
                uint mw, mh, ms;
                _MsaaTex.GetDimensions(mw, mh, ms);
                uint aw, ah, aSlices;
                _ArrTex.GetDimensions(aw, ah, aSlices);
                uint vw, vh, vd;
                _VolTex.GetDimensions(vw, vh, vd);

                // Verify dynamic *_TexelSize matches actual GetDimensions()!
                float dimErr = abs((float)aw - _ArrTex_TexelSize.z) + abs((float)vw - _VolTex_TexelSize.z);
                int2 coord = int2(clamp((int)(uv.x * mw), 0, (int)mw - 1), clamp((int)(uv.y * mh), 0, (int)mh - 1));
                float4 s0 = _MsaaTex.Load(coord, 0);
                float4 s1 = _MsaaTex.Load(coord, min(1u, ms - 1u));
                float4 aVal = _ArrTex.Sample(_Samp, float3(uv, 1.0));
                float4 vVal = _VolTex.Sample(_Samp, float3(uv, 0.5));
                return (s0 + s1 + aVal + vVal) * 0.25 + float4(dimErr, 0, 0, 0);
            }
            """;

        var vsDxbc = Compile(PassthroughVsHlsl, "vs_5_0");
        var psDxbc = Compile(psHlsl, "ps_5_0");
        var psMutated = Compile(psHlsl.Replace("s0 + s1", "s0 + s0", StringComparison.Ordinal), "ps_5_0");

        using var warp = new WarpEvaluator();
        var orig = MakePipeline(vsDxbc, psDxbc);
        var passRes = warp.Evaluate(orig, orig, EmptyProps, frames: 2);
        Assert.True(passRes.Ok, passRes.Error);
        Assert.True(passRes.ActivePixelsOrig > 100);
        Assert.Equal(0.0, passRes.Mae);

        // Distinct per-sample MSAA values: changing Load(coord, 1) -> Load(coord, 0) must diverge!
        var mutRes = warp.Evaluate(orig, MakePipeline(vsDxbc, psMutated), EmptyProps, frames: 2);
        Assert.False(mutRes.Ok);
        Assert.True(mutRes.Mae > 1e-3);
    }

    [Fact]
    public void SyntheticBuffersSupportStructuredByteAddressInstanceIdAndPsUav()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "Direct3D 11 WARP tests require Windows.");

        const string vsHlsl = """
            StructuredBuffer<float4> _PositionBuffer : register(t0);
            ByteAddressBuffer _RawBuf : register(t1);
            struct VsIn { float4 pos : POSITION; float2 uv : TEXCOORD0; uint instId : SV_InstanceID; };
            struct VsOut { float4 pos : SV_POSITION; float4 col : TEXCOORD0; nointerpolation uint instId : TEXCOORD1; };
            VsOut main(VsIn v)
            {
                VsOut o;
                float4 pA = _PositionBuffer[v.instId * 2];
                float4 pB = _PositionBuffer[v.instId * 2 + 1];
                float3 dir = normalize(pB.xyz - pA.xyz);
                float rawVal = asfloat(_RawBuf.Load((v.instId * 4) * 4));
                o.pos = float4(v.pos.xy * 0.4 + pA.xy * 0.2, 0.5, 1.0);
                o.col = float4(abs(dir) * pA.w, saturate(abs(rawVal)));
                o.instId = v.instId;
                return o;
            }
            """;

        const string psHlsl = """
            RWStructuredBuffer<float4> _OutUav : register(u1);
            struct VsOut { float4 pos : SV_POSITION; float4 col : TEXCOORD0; nointerpolation uint instId : TEXCOORD1; };
            float4 main(VsOut i) : SV_Target0
            {
                uint idx = ((((uint)i.pos.x >> 2) + ((uint)i.pos.y >> 2) * 16u) + i.instId * 256u) & 1023u;
                _OutUav[idx] = i.col;
                return i.col;
            }
            """;

        var vsDxbc = Compile(vsHlsl, "vs_5_0");
        var psDxbc = Compile(psHlsl, "ps_5_0");
        var psBadUav = Compile(psHlsl.Replace("_OutUav[idx] = i.col;", "_OutUav[idx] = i.col * 0.5;", StringComparison.Ordinal), "ps_5_0");

        var vsInfo = DxbcReflectionInspector.InspectStage(vsDxbc);
        Assert.True(vsInfo.UsesInstanceId);
        Assert.True(vsInfo.Reflection.Srvs[0].IsBuffer);
        Assert.Equal(16u, vsInfo.Reflection.Srvs[0].NumSamplesOrStride);
        Assert.True(vsInfo.Reflection.Srvs[1].IsBuffer);

        using var warp = new WarpEvaluator();
        var orig = MakePipeline(vsDxbc, psDxbc);
        var passRes = warp.Evaluate(orig, orig, EmptyProps, frames: 2);
        Assert.True(passRes.Ok, passRes.Error);
        Assert.True(passRes.ActivePixelsOrig > 100);
        Assert.NotNull(passRes.UavDiffs);
        var uavDiff = Assert.Single(passRes.UavDiffs);
        Assert.True(uavDiff.Ok);
        Assert.True(uavDiff.ModifiedOrig > 0);

        // Same RT0 color, different PS UAV output -> must FAIL!
        var badRes = warp.Evaluate(orig, MakePipeline(vsDxbc, psBadUav), EmptyProps, frames: 2);
        Assert.False(badRes.Ok);
        Assert.NotNull(badRes.UavDiffs);
        Assert.False(badRes.UavDiffs[0].Ok);
    }

    [Fact]
    public void PipelineStatisticsHandlesNegativeFallbackAndGenuineAllDiscard()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "Direct3D 11 WARP tests require Windows.");

        const string metaVsHlsl = """
            cbuffer UnityPerDraw : register(b0) { float4x4 unity_MatrixVP; };
            struct VsIn { float4 pos : POSITION; float2 uv : TEXCOORD0; };
            struct VsOut { float4 pos : SV_POSITION; float2 uv : TEXCOORD0; };
            VsOut main(VsIn v)
            {
                VsOut o;
                o.pos = mul(unity_MatrixVP, float4(v.pos.xyz * 0.5, 1.0));
                o.uv = v.uv;
                return o;
            }
            """;

        const string metaPsHlsl = """
            cbuffer Props : register(b0) { float _ClipDist; float _Cutout; };
            float4 main(float4 pos : SV_POSITION, float2 uv : TEXCOORD0) : SV_Target
            {
                clip(-1.0 - _ClipDist - _Cutout);
                return float4(uv.x, uv.y, 0.75, 1.0);
            }
            """;

        const string allDiscardPsHlsl = """
            float4 main(float4 pos : SV_POSITION, float2 uv : TEXCOORD0) : SV_Target
            {
                clip(-1.0);
                return float4(1.0, 0.0, 0.0, 1.0);
            }
            """;

        const string offscreenVsHlsl = """
            cbuffer UnityPerDraw : register(b0) { float4x4 unity_MatrixVP; };
            struct VsIn { float4 pos : POSITION; float2 uv : TEXCOORD0; };
            struct VsOut { float4 pos : SV_POSITION; float2 uv : TEXCOORD0; };
            VsOut main(VsIn v)
            {
                VsOut o;
                o.pos = mul(unity_MatrixVP, float4(v.pos.xyz, 1.0)) + float4(100.0, 100.0, 0.0, 0.0);
                o.uv = v.uv;
                return o;
            }
            """;

        var props = new Dictionary<string, ShaderContractProperty>(StringComparer.Ordinal)
        {
            ["_ClipDist"] = new("_ClipDist", 2, [0.5]),
            ["_Cutout"] = new("_Cutout", 3, [0.5, 0, 1]),
        };

        var vsDxbc = Compile(metaVsHlsl, "vs_5_0");
        var metaPsDxbc = Compile(metaPsHlsl, "ps_5_0");
        var metaPsBad = Compile(metaPsHlsl.Replace("0.75", "0.25", StringComparison.Ordinal), "ps_5_0");

        using var warp = new WarpEvaluator();

        // 1. Meta clip(-1 - _ClipDist - _Cutout): escalates to negative fallback, renders active pixels, catches body bugs!
        var metaOrig = MakePipeline(vsDxbc, metaPsDxbc);
        var metaPass = warp.Evaluate(metaOrig, metaOrig, props, frames: 2);
        Assert.True(metaPass.Ok, metaPass.Error);
        Assert.Equal("negative", metaPass.ProbeMode);
        Assert.True(metaPass.ActivePixelsOrig > 50);

        var metaFail = warp.Evaluate(metaOrig, MakePipeline(vsDxbc, metaPsBad), props, frames: 2);
        Assert.False(metaFail.Ok);
        Assert.Equal("negative", metaFail.ProbeMode);

        // 2. Genuine unconditional all-discard: passes via PipelineStatistics, fails if candidate VS clips geometry off-screen!
        var discardPsDxbc = Compile(allDiscardPsHlsl, "ps_5_0");
        var offscreenVsDxbc = Compile(offscreenVsHlsl, "vs_5_0");
        var discardOrig = MakePipeline(vsDxbc, discardPsDxbc);
        var discardPass = warp.Evaluate(discardOrig, discardOrig, EmptyProps, frames: 2);
        Assert.True(discardPass.Ok, discardPass.Error);
        Assert.Equal("all-discard-verified", discardPass.ProbeMode);
        Assert.True(discardPass.PsInvocationsOrig > 0);
        Assert.True(discardPass.PsInvocationsNew > 0);

        var brokenVsRes = warp.Evaluate(discardOrig, MakePipeline(offscreenVsDxbc, discardPsDxbc), EmptyProps, frames: 2);
        Assert.False(brokenVsRes.Ok);
        Assert.Equal(0ul, brokenVsRes.PsInvocationsNew);
    }

    [Fact]
    public void GeometryAndTessellationStagesEvaluateInWarp()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "Direct3D 11 WARP tests require Windows.");

        const string gsHlsl = """
            struct VsOut { float4 pos : SV_POSITION; float2 uv : TEXCOORD0; };
            [maxvertexcount(3)]
            void main(triangle VsOut input[3], inout TriangleStream<VsOut> stream)
            {
                [unroll]
                for (int i = 0; i < 3; i++)
                {
                    VsOut o;
                    o.pos = input[i].pos;
                    o.uv = input[i].uv * 0.8 + 0.1;
                    stream.Append(o);
                }
                stream.RestartStrip();
            }
            """;

        const string simplePsHlsl = """
            float4 main(float4 pos : SV_POSITION, float2 uv : TEXCOORD0) : SV_Target
            {
                return float4(uv.x, uv.y, 0.4, 1.0);
            }
            """;

        var vsDxbc = Compile(PassthroughVsHlsl, "vs_5_0");
        var gsDxbc = Compile(gsHlsl, "gs_5_0");
        var gsBad = Compile(gsHlsl.Replace("0.8 + 0.1", "0.2 + 0.1", StringComparison.Ordinal), "gs_5_0");
        var psDxbc = Compile(simplePsHlsl, "ps_5_0");

        using var warp = new WarpEvaluator();

        // GS pipeline
        var gsOrig = MakePipeline(vsDxbc, psDxbc, gsDxbc: gsDxbc);
        var gsPass = warp.Evaluate(gsOrig, gsOrig, EmptyProps, frames: 2);
        Assert.True(gsPass.Ok, gsPass.Error);
        Assert.True(gsPass.ActivePixelsOrig > 100);

        var gsFail = warp.Evaluate(gsOrig, MakePipeline(vsDxbc, psDxbc, gsDxbc: gsBad), EmptyProps, frames: 2);
        Assert.False(gsFail.Ok);

        // HS/DS tessellation pipeline
        const string hsVsHlsl = """
            struct VsIn { float4 pos : POSITION; float2 uv : TEXCOORD0; };
            struct Cp { float4 pos : POSITION; float2 uv : TEXCOORD0; };
            Cp main(VsIn v)
            {
                Cp o;
                o.pos = float4(v.pos.xy * 0.5, 0.5, 1.0);
                o.uv = v.uv;
                return o;
            }
            """;

        const string hsHlsl = """
            struct Cp { float4 pos : POSITION; float2 uv : TEXCOORD0; };
            struct PatchConst { float edges[3] : SV_TessFactor; float inside : SV_InsideTessFactor; };
            PatchConst PatchFn(InputPatch<Cp, 3> patch)
            {
                PatchConst pc;
                pc.edges[0] = 2.0; pc.edges[1] = 2.0; pc.edges[2] = 2.0; pc.inside = 2.0;
                return pc;
            }
            [domain("tri")]
            [partitioning("integer")]
            [outputtopology("triangle_cw")]
            [outputcontrolpoints(3)]
            [patchconstantfunc("PatchFn")]
            Cp main(InputPatch<Cp, 3> patch, uint id : SV_OutputControlPointID)
            {
                return patch[id];
            }
            """;

        const string dsHlsl = """
            struct Cp { float4 pos : POSITION; float2 uv : TEXCOORD0; };
            struct PatchConst { float edges[3] : SV_TessFactor; float inside : SV_InsideTessFactor; };
            struct DsOut { float4 pos : SV_POSITION; float2 uv : TEXCOORD0; };
            [domain("tri")]
            DsOut main(PatchConst pc, float3 bary : SV_DomainLocation, const OutputPatch<Cp, 3> patch)
            {
                DsOut o;
                o.pos = patch[0].pos * bary.x + patch[1].pos * bary.y + patch[2].pos * bary.z;
                o.uv = patch[0].uv * bary.x + patch[1].uv * bary.y + patch[2].uv * bary.z;
                return o;
            }
            """;

        var tessVsDxbc = Compile(hsVsHlsl, "vs_5_0");
        var hsDxbc = Compile(hsHlsl, "hs_5_0");
        var dsDxbc = Compile(dsHlsl, "ds_5_0");
        var dsBad = Compile(dsHlsl.Replace("patch[2].uv * bary.z;", "patch[2].uv * bary.z * 0.2;", StringComparison.Ordinal), "ds_5_0");

        var tessOrig = MakePipeline(tessVsDxbc, psDxbc, hsDxbc: hsDxbc, dsDxbc: dsDxbc);
        var tessPass = warp.Evaluate(tessOrig, tessOrig, EmptyProps, frames: 2);
        Assert.True(tessPass.Ok, tessPass.Error);
        Assert.True(tessPass.ActivePixelsOrig > 100);

        var tessFail = warp.Evaluate(tessOrig, MakePipeline(tessVsDxbc, psDxbc, hsDxbc: hsDxbc, dsDxbc: dsBad), EmptyProps, frames: 2);
        Assert.False(tessFail.Ok);
    }

    [Fact]
    public void ComputeWarpEvaluatorVerifiesRwTexRwStructInterlockedAndAppend()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "Direct3D 11 WARP tests require Windows.");

        using var computeWarp = new ComputeWarpEvaluator();

        // 1. RWTexture2D<float4> + Texture2D SRV + _Width/_Height
        const string rwTexHlsl = """
            Texture2D<float4> _InputTex : register(t0);
            RWTexture2D<float4> _OutTex : register(u0);
            cbuffer Params : register(b0) { uint _Width; uint _Height; };
            [numthreads(8, 8, 1)]
            void main(uint3 id : SV_DispatchThreadID)
            {
                if (id.x >= _Width || id.y >= _Height) return;
                float4 src = _InputTex.Load(int3(id.xy, 0));
                _OutTex[id.xy] = src * 0.5 + float4(0.1, 0.2, 0.3, 0.4);
            }
            """;
        VerifyComputePassAndFail(computeWarp, rwTexHlsl, rwTexHlsl.Replace("0.5", "0.9", StringComparison.Ordinal));

        // 2. RWStructuredBuffer<Particle> (mixed float3 + uint)
        const string rwStructHlsl = """
            struct Particle { float3 pos; uint flags; };
            StructuredBuffer<Particle> _InBuf : register(t0);
            RWStructuredBuffer<Particle> _OutBuf : register(u0);
            cbuffer Params : register(b0) { uint _Count; };
            [numthreads(64, 1, 1)]
            void main(uint3 id : SV_DispatchThreadID)
            {
                if (id.x >= _Count) return;
                Particle p = _InBuf[id.x];
                p.pos = p.pos * 1.25 + float3(0.1, -0.1, 0.05);
                p.flags = (p.flags ^ 3u) + id.x;
                _OutBuf[id.x] = p;
            }
            """;
        VerifyComputePassAndFail(computeWarp, rwStructHlsl, rwStructHlsl.Replace("^ 3u", "^ 5u", StringComparison.Ordinal));

        // 3. InterlockedAdd on RWByteAddressBuffer
        const string atomicHlsl = """
            RWByteAddressBuffer _Hist : register(u0);
            [numthreads(32, 1, 1)]
            void main(uint3 id : SV_DispatchThreadID)
            {
                uint bucket = (id.x & 7u) * 4u;
                uint prev;
                _Hist.InterlockedAdd(bucket, 1u, prev);
            }
            """;
        VerifyComputePassAndFail(computeWarp, atomicHlsl, atomicHlsl.Replace("1u, prev", "2u, prev", StringComparison.Ordinal));

        // 4. AppendStructuredBuffer<float4> (order-independent multiset + exact structure counter)
        const string appendHlsl = """
            StructuredBuffer<float4> _Src : register(t0);
            AppendStructuredBuffer<float4> _App : register(u0);
            [numthreads(32, 1, 1)]
            void main(uint3 id : SV_DispatchThreadID)
            {
                if ((id.x & 1u) == 0u && id.x < 128u)
                {
                    _App.Append(_Src[id.x] + float4(0.1, 0.2, 0.3, 0.4));
                }
            }
            """;
        var appOrig = Compile(appendHlsl, "cs_5_0");
        var appGood = Compile(appendHlsl, "cs_5_0");
        var appBadCount = Compile(appendHlsl.Replace("id.x < 128u", "id.x < 96u", StringComparison.Ordinal), "cs_5_0");

        var appPassRes = EvalCompute(computeWarp, appOrig, appGood);
        Assert.True(appPassRes.Ok, appPassRes.Error);
        var appDiff = Assert.Single(appPassRes.UavDiffs);
        Assert.Equal("AppendStructuredBuffer", appDiff.Kind);
        Assert.Equal(64u, appDiff.CounterOrig);
        Assert.Equal(64u, appDiff.CounterNew);

        var appFailRes = EvalCompute(computeWarp, appOrig, appBadCount);
        Assert.False(appFailRes.Ok);
        Assert.Equal(64u, appFailRes.UavDiffs[0].CounterOrig);
        Assert.Equal(48u, appFailRes.UavDiffs[0].CounterNew);
    }

    private static void VerifyComputePassAndFail(ComputeWarpEvaluator warp, string goodHlsl, string badHlsl)
    {
        var origDxbc = Compile(goodHlsl, "cs_5_0");
        var badDxbc = Compile(badHlsl, "cs_5_0");

        var pass = EvalCompute(warp, origDxbc, origDxbc);
        Assert.True(pass.Ok, pass.Error);
        Assert.Contains(pass.UavDiffs, u => u.ModifiedOrig > 0 && u.ModifiedNew > 0);

        var fail = EvalCompute(warp, origDxbc, badDxbc);
        Assert.False(fail.Ok);
    }

    private static Models.ComputeWarpEvalResult EvalCompute(ComputeWarpEvaluator warp, byte[] origCs, byte[] newCs)
    {
        var origInfo = DxbcReflectionInspector.InspectStage(origCs);
        var newInfo = DxbcReflectionInspector.InspectStage(newCs);
        var origB = DxbcReflectionInspector.ExtractBindingsFromDxbc(origCs);
        var newB = DxbcReflectionInspector.ExtractBindingsFromDxbc(newCs);
        return warp.Evaluate(origCs, origB, origInfo, newCs, newB, newInfo, frames: 2);
    }

    private static GraphicsPipelineInput MakePipeline(
        byte[] vsDxbc,
        byte[] psDxbc,
        byte[]? hsDxbc = null,
        byte[]? dsDxbc = null,
        byte[]? gsDxbc = null) =>
        new(
            MakeSlice(vsDxbc),
            MakeSlice(psDxbc),
            hsDxbc is not null ? MakeSlice(hsDxbc) : null,
            dsDxbc is not null ? MakeSlice(dsDxbc) : null,
            gsDxbc is not null ? MakeSlice(gsDxbc) : null);

    private static StageSlice MakeSlice(byte[] dxbc) =>
        new(
            dxbc,
            DxbcReflectionInspector.ExtractBindingsFromDxbc(dxbc),
            DxbcReflectionInspector.InspectStage(dxbc));

    private static byte[] Compile(string hlsl, string profile) =>
        Compiler.Compile(hlsl, "main", "WarpHardwareTests.hlsl", profile).ToArray();
}
