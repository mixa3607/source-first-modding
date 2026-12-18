namespace Sfm.AssetRipper.Pipeline.Modifiers.Guids;

internal static class GuidHex
{
    public static bool IsValid(ReadOnlySpan<char> value)
    {
        if (value.Length != 32)
            return false;

        foreach (var ch in value)
        {
            var isHex = ch is (>= '0' and <= '9') or (>= 'a' and <= 'f') or (>= 'A' and <= 'F');
            if (!isHex)
                return false;
        }

        return true;
    }
}
