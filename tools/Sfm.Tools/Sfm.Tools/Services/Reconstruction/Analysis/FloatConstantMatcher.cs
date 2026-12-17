namespace Sfm.Tools.Services.Reconstruction.Analysis;

public static class FloatConstantMatcher
{
    public static bool IsTrivialOrNoiseFloat(double val)
    {
        if (!double.IsFinite(val)) return true;
        var abs = Math.Abs(val);
        if (abs.Equals(1.0)) return true;
        if (abs < 1e-12 || abs > 1e15) return true;
        return false;
    }

    public static bool MatchesFloat(
        double val,
        int nbytes,
        CSharpFactsBag cs,
        IReadOnlyList<(double Value, int NBytes)> inlinedFloats)
    {
        var absVal = Math.Abs(val);
        var tol = nbytes == 4 ? 1e-5 : 1e-10;

        foreach (var cv in cs.FloatValues)
        {
            if (AlmostEqual(val, cv, tol) || AlmostEqual(-val, cv, tol))
                return true;
            if (Math.Abs(cv) > 1e-9 && (AlmostEqual(val, 1.0 / cv, tol) || AlmostEqual(-val, 1.0 / cv, tol)))
                return true;
        }

        foreach (var (iv, _) in inlinedFloats)
        {
            if (AlmostEqual(val, iv, tol) || AlmostEqual(-val, iv, tol))
                return true;
        }

        if (Math.Abs(val - Math.Round(val)) < 1e-6 && absVal < 1e9)
        {
            var asLong = (long)Math.Round(val);
            if (cs.IntValues.Contains(asLong) || cs.IntValues.Contains(-asLong))
                return true;
        }

        if (absVal > 1e-9)
        {
            var recip = 1.0 / val;
            if (Math.Abs(recip - Math.Round(recip)) < 1e-4 && Math.Abs(recip) < 1e6)
            {
                var asLong = (long)Math.Round(recip);
                if (cs.IntValues.Contains(asLong) || cs.IntValues.Contains(-asLong))
                    return true;
            }
        }

        return false;
    }

    private static bool AlmostEqual(double a, double b, double relTol)
    {
        var diff = Math.Abs(a - b);
        var scale = Math.Max(Math.Abs(a), Math.Abs(b));
        return diff <= Math.Max(relTol * scale, 1e-7);
    }
}
