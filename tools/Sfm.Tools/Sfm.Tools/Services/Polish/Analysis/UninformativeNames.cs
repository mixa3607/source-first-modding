using System.Globalization;
using System.Text.RegularExpressions;

namespace Sfm.Tools.Services.Polish.Analysis;

public static partial class UninformativeNames
{
    private static readonly HashSet<string> AllowedSingleLetter =
    [
        "i", "j", "k", "x", "y", "z", "_",
    ];

    [GeneratedRegex(
        @"^(?:num|flag|text|item|array|obj|list|val|temp|tmp|str|vector|vec|param|arg|local|var|ret|res|result|value|component|gameObject|transform|dict|dictionary|enumerator|pair|keyValuePair|key|color|rect|bounds|ray|hit|mat|material|mesh|renderer|collider|audio|clip|sprite|texture|prefab|instance|data|info|state|type|mode|index|count|len|length|size|pos|rot|scale|dir|dist|angle|time|speed|rate|ratio|weight|alpha|delta|offset|min|max|start|end|target|source|src|dst|dest|parent|child|node|entry|elem|element|record|row|col|line|path|name|id|func|action|callback|handler|evt|eventData)\d+$",
        RegexOptions.CultureInvariant)]
    private static partial Regex NumberedGenericRegex();

    [GeneratedRegex(
        @"^(?:num|flag|text|item|array|obj|list|val|temp|tmp|str|vector|vec|param|arg|local|res|ret|dictionary|enumerator|keyValuePair)$",
        RegexOptions.CultureInvariant)]
    private static partial Regex BareGenericRegex();

    public static bool IsUninformative(string name)
    {
        if (string.IsNullOrEmpty(name))
            return false;

        if (name.Length == 1)
            return !AllowedSingleLetter.Contains(name);

        if (BareGenericRegex().IsMatch(name))
            return true;

        if (NumberedGenericRegex().IsMatch(name))
            return true;

        if (ShortPrefixDigitRegex().IsMatch(name))
            return true;

        return IsObfuscatedIdentifier(name);
    }

    public static bool IsObfuscatedIdentifier(string name)
    {
        if (string.IsNullOrEmpty(name))
            return false;

        if (ConfusableObfuscatedRegex().IsMatch(name))
            return true;

        if (HexEscapedFormatIdentifierRegex().IsMatch(name))
            return true;

        if (ObfuscatedPrefixDigitsRegex().IsMatch(name))
            return true;

        foreach (var ch in name)
        {
            if (CharUnicodeInfo.GetUnicodeCategory(ch) == UnicodeCategory.Format)
                return true;
        }

        return false;
    }

    [GeneratedRegex(@"^(?:[A-Za-z]_?\d+|P_\d+|A_\d+|_\d+)$", RegexOptions.CultureInvariant)]
    private static partial Regex ShortPrefixDigitRegex();

    [GeneratedRegex(@"^(?:[OQDCS0]{6,}|[Il1]{6,})$", RegexOptions.CultureInvariant)]
    private static partial Regex ConfusableObfuscatedRegex();

    [GeneratedRegex(@"(?:_20(?:0[B-Fb-f]|2[A-Ea-e]|6[0-9A-Fa-f])){3,}", RegexOptions.CultureInvariant)]
    private static partial Regex HexEscapedFormatIdentifierRegex();

    [GeneratedRegex(@"^[A-Za-z_]\d{4,}$", RegexOptions.CultureInvariant)]
    private static partial Regex ObfuscatedPrefixDigitsRegex();
}
