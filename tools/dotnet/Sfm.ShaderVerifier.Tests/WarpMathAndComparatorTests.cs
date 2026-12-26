using System.Buffers.Binary;
using System.Collections.ObjectModel;
using System.Numerics;
using System.Text.Json;
using Sfm.Common.Models;
using Sfm.ShaderVerifier.Validation;
using Sfm.ShaderVerifier.Warp;
using Sfm.UnityShaderCompiler;
using Vortice.Direct3D;
using Xunit;

namespace Sfm.ShaderVerifier.Tests;

public sealed class WarpMathAndComparatorTests
{
    [Fact]
    public void ColumnMajorMatrixMultiplyAndInvertProduceIdentity()
    {
        var env = ProbeUniforms.BuildLogicalUniforms(
            frame: 1,
            new Dictionary<string, ShaderContractProperty>(StringComparer.Ordinal),
            ProbeMode.Default);

        var mObj = env["unity_ObjectToWorld"];
        var mInv = env["unity_WorldToObject"];
        var mV = env["unity_MatrixV"];
        var mP = env["glstate_matrix_projection"];
        var mVp = env["unity_MatrixVP"];
        var mMvp = env["UNITY_MATRIX_MVP"];
        var prod = ProbeUniforms.MulColMajor(mObj, mInv);

        for (var col = 0; col < 4; col++)
        {
            for (var row = 0; row < 4; row++)
            {
                var expected = col == row ? 1.0f : 0.0f;
                Assert.InRange(Math.Abs(prod[(col * 4) + row] - expected), 0f, 1e-5f);
            }
        }

        // Verify non-commuting order: (P * V) * M == MVP, and P != I so V != VP.
        var recomposedMvp = ProbeUniforms.MulColMajor(mP, ProbeUniforms.MulColMajor(mV, mObj));
        for (var i = 0; i < 16; i++)
            Assert.InRange(Math.Abs(recomposedMvp[i] - mMvp[i]), 0f, 1e-5f);
        Assert.Contains(Enumerable.Range(0, 16), i => Math.Abs(mV[i] - mVp[i]) > 1e-2f);
    }

    [Fact]
    public void ProbeUniformsClampsHugeRangesAndAppliesZeroFallbackSelectively()
    {
        var props = new Dictionary<string, ShaderContractProperty>(StringComparer.Ordinal)
        {
            ["_HugeSeed"] = new("_HugeSeed", 3, [500, 0, 1_000_000, 0]),
        };

        var env = ProbeUniforms.BuildLogicalUniforms(frame: 3, props, ProbeMode.Default);
        Assert.InRange(env["_HugeSeed"][0], 0.0f, 100.0f);

        var zeroed = ProbeUniforms.GetUniformValues("_UndeclaredCutout", 4, env, ProbeMode.ZeroFallback);
        Assert.All(zeroed, v => Assert.Equal(0.0f, v));

        var preservedLight = ProbeUniforms.GetUniformValues("_LightColor0", 4, env, ProbeMode.ZeroFallback);
        Assert.Contains(preservedLight, v => v > 0.1f);
    }

    [Fact]
    public void FrameComparisonAccumulatorScoresPassFailNanAndDegenerateCases()
    {
        const float sentinel = -999f;
        var origRt = MakeSolidRt(4, 4, 0.25f, 0.50f, 0.75f, 1.0f);
        var origDepth = Enumerable.Repeat(0.4f, 16).ToArray();

        // Exact match -> PASS
        var passAcc = new FrameComparisonAccumulator(4, 4, sentinel, targets: 1);
        passAcc.Accumulate([origRt], origDepth, [origRt], origDepth);
        var passRes = passAcc.Finalize(origVsUsesTransformMatrix: true);
        Assert.True(passRes.Ok);
        Assert.Equal(0.0, passRes.Mae);
        Assert.Equal(1.0, passRes.MatchRatio1e3);

        // Color divergence -> FAIL with WorstSample
        var badRt = (float[])origRt.Clone();
        badRt[0] = 0.90f;
        var failAcc = new FrameComparisonAccumulator(4, 4, sentinel, targets: 1);
        failAcc.Accumulate([origRt], origDepth, [badRt], origDepth);
        var failRes = failAcc.Finalize(origVsUsesTransformMatrix: true);
        Assert.False(failRes.Ok);
        Assert.NotNull(failRes.WorstSample);

        // NaN mismatch -> FAIL
        var nanRt = (float[])origRt.Clone();
        nanRt[4] = float.NaN;
        var nanAcc = new FrameComparisonAccumulator(4, 4, sentinel, targets: 1);
        nanAcc.Accumulate([origRt], origDepth, [nanRt], origDepth);
        var nanRes = nanAcc.Finalize(origVsUsesTransformMatrix: true);
        Assert.False(nanRes.Ok);
        Assert.Equal(1, nanRes.NanMismatches);

        // All pixels sentinel (0 active pixels): allowed only when VS doesn't use transform matrix
        var emptyRt = MakeSolidRt(4, 4, sentinel, sentinel, sentinel, sentinel);
        var degAcc1 = new FrameComparisonAccumulator(4, 4, sentinel, targets: 1);
        degAcc1.Accumulate([emptyRt], origDepth, [emptyRt], origDepth);
        Assert.True(degAcc1.Finalize(origVsUsesTransformMatrix: false).Ok);

        var degAcc2 = new FrameComparisonAccumulator(4, 4, sentinel, targets: 1);
        degAcc2.Accumulate([emptyRt], origDepth, [emptyRt], origDepth);
        Assert.False(degAcc2.Finalize(origVsUsesTransformMatrix: true).Ok);

        // Depth-only shader (0 targets): coverage comes from depth != 1.0 and depth diffs fail
        var depthOnlyAcc = new FrameComparisonAccumulator(4, 4, sentinel, targets: 0);
        depthOnlyAcc.Accumulate([], origDepth, [], origDepth);
        var depthOnlyPass = depthOnlyAcc.Finalize(origVsUsesTransformMatrix: true);
        Assert.True(depthOnlyPass.Ok);
        Assert.Equal(16, depthOnlyPass.ActivePixelsOrig);

        var badDepth = (float[])origDepth.Clone();
        badDepth[0] = 0.9f;
        var depthOnlyFail = new FrameComparisonAccumulator(4, 4, sentinel, targets: 0);
        depthOnlyFail.Accumulate([], origDepth, [], badDepth);
        Assert.False(depthOnlyFail.Finalize(origVsUsesTransformMatrix: true).Ok);

        // Small sprite with inverted clip(): discardRate uses active union, not TotalPixels
        var sparseOrig = MakeSolidRt(8, 8, sentinel, sentinel, sentinel, sentinel);
        var sparseNew = MakeSolidRt(8, 8, sentinel, sentinel, sentinel, sentinel);
        var sparseDepth = Enumerable.Repeat(0.5f, 64).ToArray();
        sparseOrig[0] = 0.5f;
        sparseOrig[1] = 0.5f;
        sparseOrig[2] = 0.5f;
        sparseOrig[3] = 1.0f;
        var sparseAcc = new FrameComparisonAccumulator(8, 8, sentinel, targets: 1);
        sparseAcc.Accumulate([sparseOrig], sparseDepth, [sparseNew], sparseDepth);
        Assert.False(sparseAcc.Finalize(origVsUsesTransformMatrix: true).Ok);
    }

    [Fact]
    public void ProbeUniformsNegativeFallbackAndDynamicTexelSizeAndComputeHints()
    {
        var props = new Dictionary<string, ShaderContractProperty>(StringComparer.Ordinal)
        {
            ["_ClipDist"] = new("_ClipDist", 2, [0.5]),
            ["_Cutout"] = new("_Cutout", 3, [0.5, 0, 1]),
            ["_Mode"] = new("_Mode", 5, [1]),
            ["_NullDef"] = new("_NullDef", 2),
        };
        var texelSizes = new Dictionary<string, float[]>(StringComparer.Ordinal)
        {
            ["_Vol_TexelSize"] = [1.0f / 16f, 1.0f / 16f, 16f, 16f],
        };
        var computeHints = ProbeUniforms.BuildComputeDimensionHints(tex2dSize: 64, tex3dSize: 16, bufferCount: 256);

        var env = ProbeUniforms.BuildLogicalUniforms(0, props, ProbeMode.NegativeFallback, texelSizes, computeHints);
        Assert.True(env["_ClipDist"][0] <= -2.0f);
        Assert.True(env["_Cutout"][0] <= -1.5f);
        Assert.True(env["_Mode"][0] <= -2.0f);
        Assert.Equal([1.0f / 16f, 1.0f / 16f, 16f, 16f], env["_Vol_TexelSize"]);
        Assert.Equal(64f, env["_Width"][0]);
        Assert.Equal(256f, env["_Count"][0]);

        var unknownNeg = ProbeUniforms.GetUniformValues("_CustomThreshold", 4, env, ProbeMode.NegativeFallback);
        Assert.All(unknownNeg, v => Assert.InRange(v, -2.5f, -1.5f));

        var preservedUnity = ProbeUniforms.GetUniformValues("unity_CustomFactor", 4, env, ProbeMode.NegativeFallback);
        Assert.All(preservedUnity, v => Assert.True(v > 0f));
    }

    [Fact]
    public void CustomMatrixUniformsSynthesizeInvertibleNearIdentityAffineMatrices()
    {
        var props = ReadOnlyDictionary<string, ShaderContractProperty>.Empty;
        var env = ProbeUniforms.BuildLogicalUniforms(frame: 1, props, ProbeMode.Default);
        var cb = new ShaderCbLayout
        {
            Name = "$Globals",
            Size = 256,
            Slot = 0,
            Vars =
            [
                new ShaderVarBinding("_LocalToWorld", Offset: 0, IsMatrix: true, Rows: 4, Cols: 4, ArraySize: 0),
                new ShaderVarBinding("_NormalMat", Offset: 64, IsMatrix: true, Rows: 3, Cols: 3, ArraySize: 0),
                new ShaderVarBinding("_Bones", Offset: 112, IsMatrix: true, Rows: 4, Cols: 4, ArraySize: 2),
            ],
        };

        var bytes = ProbeUniforms.BuildConstantBufferBytes(cb, DxbcStageInfo.Empty.Reflection, env, props, ProbeMode.Default);
        var m4 = new float[16];
        for (var i = 0; i < 16; i++)
            m4[i] = BinaryPrimitives.ReadSingleLittleEndian(bytes.AsSpan(i * 4, 4));

        // Affine column-major: columns 0..2 have w=0, translation column 3 has w=1, and matrix is invertible.
        Assert.Equal(0.0f, m4[3]);
        Assert.Equal(0.0f, m4[7]);
        Assert.Equal(0.0f, m4[11]);
        Assert.Equal(1.0f, m4[15]);
        var mat4 = new Matrix4x4(
            m4[0], m4[1], m4[2], m4[3],
            m4[4], m4[5], m4[6], m4[7],
            m4[8], m4[9], m4[10], m4[11],
            m4[12], m4[13], m4[14], m4[15]);
        Assert.True(Math.Abs(mat4.GetDeterminant()) > 0.5f);

        // 3x3 diagonal near 1, off-diagonals small.
        var m30 = BinaryPrimitives.ReadSingleLittleEndian(bytes.AsSpan(64, 4));
        var m34 = BinaryPrimitives.ReadSingleLittleEndian(bytes.AsSpan(64 + 16 + 4, 4));
        var m38 = BinaryPrimitives.ReadSingleLittleEndian(bytes.AsSpan(64 + 32 + 8, 4));
        Assert.InRange(m30, 0.8f, 1.1f);
        Assert.InRange(m34, 0.8f, 1.1f);
        Assert.InRange(m38, 0.8f, 1.1f);

        // Matrix array elements have distinct entries and valid w=1.
        var bone0M00 = BinaryPrimitives.ReadSingleLittleEndian(bytes.AsSpan(112, 4));
        var bone1M00 = BinaryPrimitives.ReadSingleLittleEndian(bytes.AsSpan(112 + 64, 4));
        var bone1W = BinaryPrimitives.ReadSingleLittleEndian(bytes.AsSpan(112 + 64 + 60, 4));
        Assert.NotEqual(bone0M00, bone1M00);
        Assert.Equal(1.0f, bone1W);
    }

    [Fact]
    public void FrameComparisonAccumulatorDistinguishesValidAllDiscardFromBrokenVs()
    {
        const float sentinel = -999f;
        var emptyRt = MakeSolidRt(4, 4, sentinel, sentinel, sentinel, sentinel);
        var clearDepth = Enumerable.Repeat(1.0f, 16).ToArray();

        // Both rasterized geometry (PSInvocations > 0 and comparable) and discarded 100% -> PASS as all-discard-verified
        var validDiscardAcc = new FrameComparisonAccumulator(4, 4, sentinel, targets: 1);
        validDiscardAcc.Accumulate([emptyRt], clearDepth, [emptyRt], clearDepth);
        validDiscardAcc.RecordPipelineStats(origPrimitives: 16, newPrimitives: 16, origPsInvocations: 1000, newPsInvocations: 1000);
        var validRes = validDiscardAcc.Finalize(origVsUsesTransformMatrix: true);
        Assert.True(validRes.Ok);
        Assert.Equal("all-discard-verified", validRes.ProbeMode);

        // Broken candidate VS (orig had PS invocations, candidate had 0) -> FAIL with clear error
        var brokenVsAcc = new FrameComparisonAccumulator(4, 4, sentinel, targets: 1);
        brokenVsAcc.Accumulate([emptyRt], clearDepth, [emptyRt], clearDepth);
        brokenVsAcc.RecordPipelineStats(origPrimitives: 16, newPrimitives: 0, origPsInvocations: 1000, newPsInvocations: 0);
        var brokenRes = brokenVsAcc.Finalize(origVsUsesTransformMatrix: true);
        Assert.False(brokenRes.Ok);
        Assert.Contains("PS invocations mismatch", brokenRes.Error, StringComparison.Ordinal);
    }

    [Fact]
    public void UavComparisonAccumulatorHandlesRawSubnormalsAndAppendMultisetSorting()
    {
        // 1. Raw ByteAddressBuffer: small integer 1 vs 2 (IEEE-754 subnormals!) must NOT pass as float tolerance!
        var rawRefl = new ReflectedUavBinding(
            0, "_Raw", ShaderInputType.UnorderedAccessViewRWByteAddress,
            ShaderResourceViewDimension.BufferExtended, ResourceReturnType.Mixed,
            Stride: 4u, ComponentCount: 1, HasCounter: false, IsAppendOrConsume: false);
        var seed = new byte[8];
        var orig = new byte[8];
        var cand = new byte[8];
        BinaryPrimitives.WriteUInt32LittleEndian(orig.AsSpan(0, 4), 1u);
        BinaryPrimitives.WriteUInt32LittleEndian(cand.AsSpan(0, 4), 2u);
        BinaryPrimitives.WriteSingleLittleEndian(orig.AsSpan(4, 4), 1.5000f);
        BinaryPrimitives.WriteSingleLittleEndian(cand.AsSpan(4, 4), 1.5002f);

        var rawAcc = new UavComparisonAccumulator("_Raw", 0, 0, "RWByteAddressBuffer", rawRefl, null, 4u, SyntheticBuffers.KeepCounterSentinel);
        rawAcc.Accumulate(seed, orig, cand, null, null);
        var rawReport = rawAcc.FinalizeReport();
        Assert.False(rawReport.Ok);
        Assert.Equal(1, rawReport.BitwiseMismatches);

        // 2. AppendStructuredBuffer: reversed order matches after canonical sorting, count mismatch fails!
        var appRefl = new ReflectedUavBinding(
            0, "_Append", ShaderInputType.UnorderedAccessViewAppendStructured,
            ShaderResourceViewDimension.Buffer, ResourceReturnType.Mixed,
            Stride: 8u, ComponentCount: 1, HasCounter: true, IsAppendOrConsume: true);
        var appOrig = new byte[16];
        var appNew = new byte[16];
        BinaryPrimitives.WriteSingleLittleEndian(appOrig.AsSpan(0, 4), 1.0f);
        BinaryPrimitives.WriteSingleLittleEndian(appOrig.AsSpan(4, 4), 2.0f);
        BinaryPrimitives.WriteSingleLittleEndian(appOrig.AsSpan(8, 4), 3.0f);
        BinaryPrimitives.WriteSingleLittleEndian(appOrig.AsSpan(12, 4), 4.0f);
        // Reversed element order in candidate
        BinaryPrimitives.WriteSingleLittleEndian(appNew.AsSpan(0, 4), 3.0f);
        BinaryPrimitives.WriteSingleLittleEndian(appNew.AsSpan(4, 4), 4.0f);
        BinaryPrimitives.WriteSingleLittleEndian(appNew.AsSpan(8, 4), 1.0f);
        BinaryPrimitives.WriteSingleLittleEndian(appNew.AsSpan(12, 4), 2.0f);

        var appAcc = new UavComparisonAccumulator("_Append", 0, 0, "AppendStructuredBuffer", appRefl, null, 8u, 0u);
        appAcc.Accumulate(new byte[16], appOrig, appNew, counterOrig: 2u, counterNew: 2u);
        var appReport = appAcc.FinalizeReport();
        Assert.True(appReport.Ok);
        Assert.Equal(2u, appReport.CounterOrig);
        Assert.Equal(2u, appReport.CounterNew);

        var appBadAcc = new UavComparisonAccumulator("_Append", 0, 0, "AppendStructuredBuffer", appRefl, null, 8u, 0u);
        appBadAcc.Accumulate(new byte[16], appOrig, appNew, counterOrig: 2u, counterNew: 1u);
        Assert.False(appBadAcc.FinalizeReport().Ok);
    }

    [Fact]
    public void ConstantBufferPackingRespectsUnityShaderParamTypeWithoutRdef()
    {
        const string stageParamsJson = """
            {
              "cbBindings": [{ "name": "$Globals", "cbSlot": 0 }],
              "constantBuffers": [
                {
                  "name": "$Globals",
                  "size": 32,
                  "fields": [
                    { "name": "_Face", "offset": 0, "rows": 1, "cols": 1, "arraySize": 0, "type": 1 },
                    { "name": "_Flip", "offset": 4, "rows": 1, "cols": 1, "arraySize": 0, "type": 2 },
                    { "name": "_Mask", "offset": 8, "rows": 1, "cols": 1, "arraySize": 0, "type": 5 },
                    { "name": "_HalfScale", "offset": 12, "rows": 1, "cols": 1, "arraySize": 0, "type": 3 },
                    { "name": "_Gain", "offset": 16, "rows": 1, "cols": 1, "arraySize": 0, "type": 0 }
                  ],
                  "matrices": []
                }
              ],
              "textures": []
            }
            """;

        var jsonOpts = new JsonSerializerOptions { PropertyNameCaseInsensitive = true };
        var stageParams = JsonSerializer.Deserialize<ShaderStageParams>(stageParamsJson, jsonOpts)!;
        var bindings = BindingValidator.ToStageBindings(stageParams);
        var cb = bindings.ConstantBuffers["$Globals"];

        // Unity legacy Properties declares Float (type=2) even when HLSL uses int/uint/bool.
        var props = new Dictionary<string, ShaderContractProperty>(StringComparer.Ordinal)
        {
            ["_Face"] = new("_Face", type: 2, def: [0.0]),
            ["_Flip"] = new("_Flip", type: 2, def: [0.0]),
            ["_Mask"] = new("_Mask", type: 2, def: [0.0]),
            ["_HalfScale"] = new("_HalfScale", type: 2, def: [0.0]),
            ["_Gain"] = new("_Gain", type: 2, def: [0.0]),
        };

        var env = ProbeUniforms.BuildLogicalUniforms(frame: 0, props, ProbeMode.Default);
        var raw = ProbeUniforms.BuildConstantBufferBytes(cb, DxbcStageInfo.Empty.Reflection, env, props, ProbeMode.Default);

        var faceInt = BinaryPrimitives.ReadInt32LittleEndian(raw.AsSpan(0, 4));
        var flipBool = BinaryPrimitives.ReadInt32LittleEndian(raw.AsSpan(4, 4));
        var maskUInt = BinaryPrimitives.ReadUInt32LittleEndian(raw.AsSpan(8, 4));
        var halfFloat = BinaryPrimitives.ReadSingleLittleEndian(raw.AsSpan(12, 4));
        var gainFloat = BinaryPrimitives.ReadSingleLittleEndian(raw.AsSpan(16, 4));

        Assert.InRange(faceInt, 0, 3);
        Assert.InRange(flipBool, 0, 1);
        Assert.InRange(maskUInt, 0u, 3u);
        Assert.InRange(halfFloat, 0.1f, 2.0f);
        Assert.InRange(gainFloat, 0.1f, 2.0f);
    }

    [Fact]
    public void ConstantBufferPackingExplicitFloatOverridesIntegerPropertyAndHandlesMinPrecisionInts()
    {
        const string stageParamsJson = """
            {
              "cbBindings": [{ "name": "$Globals", "cbSlot": 0 }],
              "constantBuffers": [
                {
                  "name": "$Globals",
                  "size": 32,
                  "fields": [
                    { "name": "_ModeAsFloat", "offset": 0, "rows": 1, "cols": 1, "arraySize": 0, "type": 0 },
                    { "name": "_MinSigned", "offset": 4, "rows": 1, "cols": 1, "arraySize": 0, "type": 4 },
                    { "name": "_MinUnsigned", "offset": 8, "rows": 1, "cols": 1, "arraySize": 0, "type": 5 }
                  ],
                  "matrices": []
                }
              ],
              "textures": []
            }
            """;

        var jsonOpts = new JsonSerializerOptions { PropertyNameCaseInsensitive = true };
        var stageParams = JsonSerializer.Deserialize<ShaderStageParams>(stageParamsJson, jsonOpts)!;
        var cb = BindingValidator.ToStageBindings(stageParams).ConstantBuffers["$Globals"];

        // _ModeAsFloat is declared Integer (type=5) in Properties, but HLSL declares float (type=0).
        var props = new Dictionary<string, ShaderContractProperty>(StringComparer.Ordinal)
        {
            ["_ModeAsFloat"] = new("_ModeAsFloat", type: 5, def: [1.0]),
            ["_MinSigned"] = new("_MinSigned", type: 2, def: [0.0]),
            ["_MinUnsigned"] = new("_MinUnsigned", type: 2, def: [0.0]),
        };
        var env = ProbeUniforms.BuildLogicalUniforms(frame: 0, props, ProbeMode.Default);

        // Stripped RDEF: explicit type=0 must NOT fall through to Integer property (must write IEEE-754 1.0f, not int 1).
        var strippedBytes = ProbeUniforms.BuildConstantBufferBytes(cb, DxbcStageInfo.Empty.Reflection, env, props, ProbeMode.Default);
        var modeFloat = BinaryPrimitives.ReadSingleLittleEndian(strippedBytes.AsSpan(0, 4));
        Assert.Equal(1.0f, modeFloat);

        // RDEF with min-precision integer types must write integer bits (matching stripped Short/UInt), not float bits.
        var rdefRefl = new StageReflectionInfo(
            [],
            [],
            [],
            new Dictionary<string, ShaderVariableType>(StringComparer.Ordinal)
            {
                ["_ModeAsFloat"] = ShaderVariableType.Float,
                ["_MinSigned"] = ShaderVariableType.Minint16,
                ["_MinUnsigned"] = ShaderVariableType.Minuint16,
            });
        var rdefBytes = ProbeUniforms.BuildConstantBufferBytes(cb, rdefRefl, env, props, ProbeMode.Default);
        Assert.Equal(strippedBytes, rdefBytes);
        Assert.InRange(BinaryPrimitives.ReadInt32LittleEndian(rdefBytes.AsSpan(4, 4)), 0, 3);
        Assert.InRange(BinaryPrimitives.ReadUInt32LittleEndian(rdefBytes.AsSpan(8, 4)), 0u, 3u);
    }

    [Fact]
    public void UavPairingHarmonizesTypedComponentCountAcrossStrippedRdefAndRejectsRealMismatch()
    {
        var bindings = new CompiledStageBindings();
        bindings.Uavs.Add(new ShaderUavSlot("_OutTex", Slot: 0));

        // Stripped DXBC decoder reports ComponentCount=4 (FXC 0x5555 mask) with empty ReflectedName;
        // RDEF-bearing candidate reports exact ComponentCount=1 for RWTexture2D<float>.
        var strippedOrig = new StageReflectionInfo(
            [],
            new Dictionary<int, ReflectedUavBinding>
            {
                [0] = new(0, "", ShaderInputType.UnorderedAccessViewRWTyped, ShaderResourceViewDimension.Texture2D,
                    ResourceReturnType.Float, Stride: 0u, ComponentCount: 4, HasCounter: false, IsAppendOrConsume: false),
            },
            [],
            new Dictionary<string, ShaderVariableType>(StringComparer.Ordinal));

        var rdefCand1 = new StageReflectionInfo(
            [],
            new Dictionary<int, ReflectedUavBinding>
            {
                [0] = new(0, "_OutTex", ShaderInputType.UnorderedAccessViewRWTyped, ShaderResourceViewDimension.Texture2D,
                    ResourceReturnType.Float, Stride: 0u, ComponentCount: 1, HasCounter: false, IsAppendOrConsume: false),
            },
            [],
            new Dictionary<string, ShaderVariableType>(StringComparer.Ordinal));

        Assert.True(UavPairing.TryPairUavs(bindings, strippedOrig, bindings, rdefCand1, out var paired, out var err), err);
        var acc = Assert.Single(UavComparisonAccumulator.CreateAll(paired));

        // 4 single-channel float texels (16 bytes total): if accumulator still used orig's stride=16 instead of harmonized 4,
        // TotalElements would be 1 instead of 4.
        var seed = new byte[16];
        var data = new byte[16];
        for (var i = 0; i < 4; i++)
            BinaryPrimitives.WriteSingleLittleEndian(data.AsSpan(i * 4, 4), i + 1.0f);
        acc.Accumulate(seed, data, data, null, null);
        var report = acc.FinalizeReport();
        Assert.True(report.Ok);
        Assert.Equal(4, report.TotalElements);

        // When BOTH sides have RDEF and disagree on ComponentCount (4 vs 1), pairing must fail!
        var rdefOrig4 = new StageReflectionInfo(
            [],
            new Dictionary<int, ReflectedUavBinding>
            {
                [0] = new(0, "_OutTex", ShaderInputType.UnorderedAccessViewRWTyped, ShaderResourceViewDimension.Texture2D,
                    ResourceReturnType.Float, Stride: 0u, ComponentCount: 4, HasCounter: false, IsAppendOrConsume: false),
            },
            [],
            new Dictionary<string, ShaderVariableType>(StringComparer.Ordinal));

        Assert.False(UavPairing.TryPairUavs(bindings, rdefOrig4, bindings, rdefCand1, out _, out var mismatchErr));
        Assert.Contains("component count", mismatchErr, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void UavRawByteAddressRespectsPreferBitwiseRawForNormalFloatBitPatterns()
    {
        var rawRefl = new ReflectedUavBinding(
            0, "_Raw", ShaderInputType.UnorderedAccessViewRWByteAddress,
            ShaderResourceViewDimension.BufferExtended, ResourceReturnType.Mixed,
            Stride: 4u, ComponentCount: 1, HasCounter: false, IsAppendOrConsume: false);

        // Two uint values whose IEEE-754 float bit patterns differ by < 1e-6 (1.0f vs 1.0000001f).
        // Under preferBitwiseRaw=true (InterlockedAdd), this MUST be flagged as a bitwise mismatch.
        var seed = new byte[4];
        var orig = new byte[4];
        var cand = new byte[4];
        BinaryPrimitives.WriteUInt32LittleEndian(orig, 0x3F800000u);
        BinaryPrimitives.WriteUInt32LittleEndian(cand, 0x3F800001u);

        var acc = new UavComparisonAccumulator(
            "_Raw", 0, 0, "RWByteAddressBuffer", rawRefl, null, 4u, SyntheticBuffers.KeepCounterSentinel,
            preferBitwiseRaw: true);
        acc.Accumulate(seed, orig, cand, null, null);
        var report = acc.FinalizeReport();
        Assert.False(report.Ok);
        Assert.Equal(1, report.BitwiseMismatches);
    }

    private static float[] MakeSolidRt(int w, int h, float r, float g, float b, float a)
    {
        var buf = new float[w * h * 4];
        for (var i = 0; i < w * h; i++)
        {
            buf[(i * 4) + 0] = r;
            buf[(i * 4) + 1] = g;
            buf[(i * 4) + 2] = b;
            buf[(i * 4) + 3] = a;
        }

        return buf;
    }
}
