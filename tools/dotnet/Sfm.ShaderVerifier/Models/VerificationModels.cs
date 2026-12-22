namespace Sfm.ShaderVerifier.Models;

public readonly record struct SignatureElement(
    string SemanticName,
    uint SemanticIndex,
    uint Register,
    uint ComponentType,
    byte Mask,
    byte ReadWriteMask);

public sealed class WarpEvalResult
{
    public bool Ok { get; set; }

    public string? Error { get; set; }

    public int TargetCount { get; set; } = 1;

    public int TotalPixels { get; set; }

    public int ActivePixelsOrig { get; set; }

    public int ActivePixelsNew { get; set; }

    public int DiscardMismatches { get; set; }

    public int NanMismatches { get; set; }

    public double Mae { get; set; }

    public double[] ChannelMae { get; } = new double[4];

    public double DepthMae { get; set; }

    public double MaxAbsErr { get; set; }

    public double MatchRatio1e3 { get; set; }

    public string? WorstSample { get; set; }
}
