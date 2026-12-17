using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.CodeAnalysis.CSharp;

namespace Sfm.Tools.Services.Roslyn;

public static partial class TypeNameHelper
{
    public static string ToMetadataName(string fullType)
    {
        if (!fullType.Contains('<'))
            return fullType;

        var parts = SplitSegments(fullType, splitPlus: true);
        var sb = new StringBuilder(fullType.Length);
        foreach (var (sep, segment) in parts)
        {
            if (sep != '\0')
                sb.Append(sep);

            var lt = segment.IndexOf('<');
            var gt = lt >= 0 ? segment.LastIndexOf('>') : -1;
            if (lt >= 0 && gt > lt)
            {
                var arity = CountTypeParameters(segment.AsSpan(lt + 1, gt - lt - 1));
                sb.Append(segment, 0, lt).Append('`').Append(arity);
            }
            else
            {
                sb.Append(segment);
            }
        }

        return sb.ToString();
    }

    public static string StripGenericArgs(string fullType)
    {
        if (!fullType.Contains('<'))
            return fullType;

        var parts = SplitSegments(fullType, splitPlus: true);
        var sb = new StringBuilder(fullType.Length);
        foreach (var (sep, segment) in parts)
        {
            if (sep != '\0')
                sb.Append(sep);

            var lt = segment.IndexOf('<');
            sb.Append(lt >= 0 ? segment[..lt] : segment);
        }

        return sb.ToString();
    }

    public static (string Namespace, string Name, int Arity) SplitGenericArity(string fullType)
    {
        var parts = SplitSegments(fullType, splitPlus: false);
        var last = parts[^1].Segment;
        var ns = parts.Count > 1 ? string.Join('.', parts.Take(parts.Count - 1).Select(p => p.Segment)) : "";

        var lt = last.IndexOf('<');
        if (lt < 0)
            return (ns, last, 0);

        var gt = last.LastIndexOf('>');
        var arity = gt > lt ? CountTypeParameters(last.AsSpan(lt + 1, gt - lt - 1)) : 0;
        return (ns, last[..lt], arity);
    }

    public static bool TryExtractBackingPropertyName(string fieldName, out string propertyName)
    {
        var match = BackingFieldRegex().Match(fieldName);
        if (match.Success)
        {
            propertyName = match.Groups[1].Value;
            return true;
        }

        propertyName = "";
        return false;
    }

    public static bool HasInvisibleFormatChars(string? text)
    {
        if (string.IsNullOrEmpty(text))
            return false;
        foreach (var ch in text)
        {
            if (CharUnicodeInfo.GetUnicodeCategory(ch) == UnicodeCategory.Format)
                return true;
        }

        return false;
    }

    public static bool HasHexEscapedFormatChars(string? text) =>
        !string.IsNullOrEmpty(text) && HexEscapedFormatIdentifierRegex().IsMatch(text);

    public static bool IsCompilerGeneratedName(string? name) =>
        !string.IsNullOrEmpty(name) &&
        (name.Contains('<', StringComparison.Ordinal) ||
         name.Contains('>', StringComparison.Ordinal) ||
         name.StartsWith('$') ||
         name.StartsWith("CS$<>", StringComparison.Ordinal) ||
         name.StartsWith("_003C", StringComparison.Ordinal));

    public static string StripGenericArity(string name) =>
        string.IsNullOrEmpty(name) || !name.Contains('`')
            ? name
            : GenericAritySuffixRegex().Replace(name, string.Empty);

    public static string GetShortName(string fullName)
    {
        var lastDot = fullName.LastIndexOf('.');
        return lastDot >= 0 ? fullName[(lastDot + 1)..] : fullName;
    }

    public static bool IsValidCSharpIdentifier(string? name) =>
        !string.IsNullOrEmpty(name) &&
        !HasInvisibleFormatChars(name) &&
        SyntaxFacts.IsValidIdentifier(name);

    public static bool IsValidCSharpMethodName(string? name)
    {
        if (string.IsNullOrEmpty(name) || HasInvisibleFormatChars(name))
            return false;
        if (name is ".ctor" or ".cctor")
            return true;
        var lastDot = name.LastIndexOf('.');
        var member = lastDot >= 0 ? name[(lastDot + 1)..] : name;
        return SyntaxFacts.IsValidIdentifier(member);
    }

    private static List<(char Sep, string Segment)> SplitSegments(string fullType, bool splitPlus)
    {
        var result = new List<(char, string)>();
        var depth = 0;
        var start = 0;
        var prevSep = '\0';
        for (var i = 0; i < fullType.Length; i++)
        {
            var ch = fullType[i];
            if (ch == '<')
            {
                depth++;
            }
            else if (ch == '>')
            {
                depth--;
            }
            else if (depth == 0 && (ch == '.' || (splitPlus && ch == '+')))
            {
                result.Add((prevSep, fullType[start..i]));
                prevSep = ch;
                start = i + 1;
            }
        }

        result.Add((prevSep, fullType[start..]));
        return result;
    }

    private static int CountTypeParameters(ReadOnlySpan<char> inside)
    {
        var depth = 0;
        var count = 1;
        foreach (var ch in inside)
        {
            switch (ch)
            {
                case '<':
                    depth++;
                    break;
                case '>':
                    depth--;
                    break;
                case ',' when depth == 0:
                    count++;
                    break;
            }
        }

        return count;
    }

    [GeneratedRegex("^<([^>]+)>k__BackingField$")]
    private static partial Regex BackingFieldRegex();

    [GeneratedRegex(@"(?:_20(?:0[B-Fb-f]|2[A-Ea-e]|6[0-9A-Fa-f])){3,}", RegexOptions.CultureInvariant)]
    private static partial Regex HexEscapedFormatIdentifierRegex();

    [GeneratedRegex(@"`\d+", RegexOptions.CultureInvariant)]
    private static partial Regex GenericAritySuffixRegex();
}
