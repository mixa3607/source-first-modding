using Sfm.Common.Models;
using Sfm.ShaderVerifier.Warp;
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
            zeroFallback: false);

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

        var env = ProbeUniforms.BuildLogicalUniforms(frame: 3, props, zeroFallback: false);
        Assert.InRange(env["_HugeSeed"][0], 0.0f, 100.0f);

        var zeroed = ProbeUniforms.GetUniformValues("_UndeclaredCutout", 4, env, zeroFallback: true);
        Assert.All(zeroed, v => Assert.Equal(0.0f, v));

        var preservedLight = ProbeUniforms.GetUniformValues("_LightColor0", 4, env, zeroFallback: true);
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
