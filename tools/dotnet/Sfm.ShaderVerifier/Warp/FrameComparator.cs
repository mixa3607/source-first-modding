using System.Globalization;
using Sfm.Common.Models;
using Sfm.ShaderVerifier.Models;

namespace Sfm.ShaderVerifier.Warp;

public sealed class FrameComparisonAccumulator
{
    private const float DepthClearValue = 1.0f;

    private readonly int _width;
    private readonly int _height;
    private readonly float _sentinel;
    private readonly int _targets;
    private readonly double[] _chanSum = new double[4];

    private double _sumErr;
    private double _depthSum;
    private int _depthCount;
    private double _maxErr;
    private int _matched1e3;
    private int _activeSlotCount;
    private string? _worstSample;

    public WarpEvalResult Result { get; }

    public FrameComparisonAccumulator(int width, int height, float sentinel, int targets)
    {
        _width = width;
        _height = height;
        _sentinel = sentinel;
        _targets = targets;
        Result = new WarpEvalResult { TargetCount = targets };
    }

    public void RecordPipelineStats(
        ulong origPrimitives,
        ulong newPrimitives,
        ulong origPsInvocations,
        ulong newPsInvocations)
    {
        Result.RasterizedPrimitivesOrig += origPrimitives;
        Result.RasterizedPrimitivesNew += newPrimitives;
        Result.PsInvocationsOrig += origPsInvocations;
        Result.PsInvocationsNew += newPsInvocations;
    }

    public void SetProbeMode(string mode) => Result.ProbeMode = mode;

    public void SetUavDiffs(List<ComputeUavDiffReport>? diffs) =>
        Result.UavDiffs = diffs is { Count: > 0 } ? diffs : null;

    public void Accumulate(float[][] origRts, float[] origDepth, float[][] newRts, float[] newDepth)
    {
        var pxCount = _width * _height;
        Result.TotalPixels += pxCount;

        for (var p = 0; p < pxCount; p++)
        {
            var b = p * 4;
            var origWritten = IsPixelWritten(origRts, origDepth, p, b);
            var newWritten = IsPixelWritten(newRts, newDepth, p, b);
            if (origWritten)
                Result.ActivePixelsOrig++;
            if (newWritten)
                Result.ActivePixelsNew++;
            if (origWritten != newWritten)
            {
                Result.DiscardMismatches++;
                continue;
            }

            if (!origWritten)
                continue;

            var origD = origDepth[p];
            var newD = newDepth[p];
            if (IsNonFinite(origD) || IsNonFinite(newD))
            {
                if (!SameNonFiniteKind(origD, newD))
                    Result.NanMismatches++;
            }
            else
            {
                _depthSum += Math.Abs((double)origD - newD);
                _depthCount++;
            }

            for (var rt = 0; rt < _targets; rt++)
            {
                var origRtW = IsWritten(origRts[rt], b);
                var newRtW = IsWritten(newRts[rt], b);
                if (!origRtW && !newRtW)
                    continue;

                _activeSlotCount++;
                var slotOk = true;
                for (var c = 0; c < 4; c++)
                {
                    var a = origRts[rt][b + c];
                    var d = newRts[rt][b + c];
                    if (IsNonFinite(a) || IsNonFinite(d))
                    {
                        if (!SameNonFiniteKind(a, d))
                        {
                            Result.NanMismatches++;
                            slotOk = false;
                        }

                        continue;
                    }

                    var diff = Math.Abs((double)a - d);
                    _sumErr += diff;
                    _chanSum[c] += diff;
                    if (diff > _maxErr)
                    {
                        _maxErr = diff;
                        var px = p % _width;
                        var py = p / _width;
                        _worstSample = string.Format(
                            CultureInfo.InvariantCulture,
                            "RT{0}@({1},{2}) orig=({3:F4},{4:F4},{5:F4},{6:F4}) new=({7:F4},{8:F4},{9:F4},{10:F4})",
                            rt, px, py,
                            origRts[rt][b], origRts[rt][b + 1], origRts[rt][b + 2], origRts[rt][b + 3],
                            newRts[rt][b], newRts[rt][b + 1], newRts[rt][b + 2], newRts[rt][b + 3]);
                    }

                    if (diff > 1e-3)
                        slotOk = false;
                }

                if (slotOk)
                    _matched1e3++;
            }
        }
    }

    public WarpEvalResult Finalize(bool origVsUsesTransformMatrix)
    {
        Result.Mae = _activeSlotCount > 0 ? _sumErr / (_activeSlotCount * 4.0) : 0.0;
        for (var c = 0; c < 4; c++)
            Result.ChannelMae[c] = _activeSlotCount > 0 ? _chanSum[c] / _activeSlotCount : 0.0;
        Result.DepthMae = _depthCount > 0 ? _depthSum / _depthCount : 0.0;
        Result.MaxAbsErr = _maxErr;
        Result.MatchRatio1e3 = _activeSlotCount > 0 ? (double)_matched1e3 / _activeSlotCount : 0.0;
        Result.WorstSample = _maxErr > 1e-3 ? _worstSample : null;

        var psInvocationsComparable =
            Result.PsInvocationsOrig > 0 &&
            Result.PsInvocationsNew > 0 &&
            Math.Abs((double)Result.PsInvocationsOrig - Result.PsInvocationsNew) /
                Math.Max(Result.PsInvocationsOrig, Result.PsInvocationsNew) < 0.05;

        var validAllDiscard =
            Result.ActivePixelsOrig == 0 &&
            Result.ActivePixelsNew == 0 &&
            Result.DiscardMismatches == 0 &&
            psInvocationsComparable;

        var intentionallyDegenerate =
            Result.ActivePixelsOrig == 0 &&
            Result.ActivePixelsNew == 0 &&
            !origVsUsesTransformMatrix;

        var coverageOk =
            (Result.ActivePixelsOrig > 0 && Result.ActivePixelsNew > 0) ||
            validAllDiscard ||
            intentionallyDegenerate;

        if (validAllDiscard)
            Result.ProbeMode = "all-discard-verified";

        var uavOk = Result.UavDiffs is null || Result.UavDiffs.All(u => u.Ok);

        var activeUnion = (Result.ActivePixelsOrig + Result.ActivePixelsNew + Result.DiscardMismatches) / 2;
        var discardRate = activeUnion > 0 ? (double)Result.DiscardMismatches / activeUnion : 0.0;
        Result.Ok = coverageOk &&
                    uavOk &&
                    Result.NanMismatches == 0 &&
                    discardRate < 0.005 &&
                    Result.Mae < 1e-3 &&
                    Result.DepthMae < 1e-3;

        if (!coverageOk)
        {
            Result.Error = (Result.PsInvocationsOrig > 0) != (Result.PsInvocationsNew > 0)
                ? $"Zero rendered pixels (PS invocations mismatch: orig={Result.PsInvocationsOrig}, new={Result.PsInvocationsNew})"
                : $"Zero rendered pixels (orig={Result.ActivePixelsOrig}, new={Result.ActivePixelsNew})";
        }
        else if (!uavOk)
        {
            var failedNames = string.Join(", ", Result.UavDiffs!.Where(u => !u.Ok).Select(u => u.Name));
            Result.Error = $"PS UAV mismatch: {failedNames}";
        }

        return Result;
    }

    private bool IsPixelWritten(float[][] rts, float[] depth, int p, int b)
    {
        if (_targets == 0)
            return IsNonFinite(depth[p]) || Math.Abs(depth[p] - DepthClearValue) > 1e-6f;

        for (var rt = 0; rt < _targets; rt++)
        {
            if (IsWritten(rts[rt], b))
                return true;
        }

        return false;
    }

    private bool IsWritten(float[] buf, int b) =>
        !(Math.Abs(buf[b] - _sentinel) < 1e-3f &&
          Math.Abs(buf[b + 1] - _sentinel) < 1e-3f &&
          Math.Abs(buf[b + 2] - _sentinel) < 1e-3f &&
          Math.Abs(buf[b + 3] - _sentinel) < 1e-3f);

    private static bool IsNonFinite(float v) => float.IsNaN(v) || float.IsInfinity(v);

    private static bool SameNonFiniteKind(float a, float b) =>
        (float.IsNaN(a) && float.IsNaN(b)) ||
        (float.IsPositiveInfinity(a) && float.IsPositiveInfinity(b)) ||
        (float.IsNegativeInfinity(a) && float.IsNegativeInfinity(b));
}
