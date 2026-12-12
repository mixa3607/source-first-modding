using System.Text.RegularExpressions;

namespace Sfm.Tools.Commands.Reconstruction.Verification;

internal static partial class TypeNameHelper
{
    public static string ToMetadataName(string fullType)
    {
        if (!fullType.Contains('<'))
            return fullType;

        var parts = SplitSegments(fullType);
        for (var i = 0; i < parts.Count; i++)
        {
            var lt = parts[i].IndexOf('<');
            if (lt < 0)
                continue;
            var gt = parts[i].LastIndexOf('>');
            if (gt <= lt)
                continue;
            var arity = CountTypeParameters(parts[i].AsSpan(lt + 1, gt - lt - 1));
            parts[i] = $"{parts[i][..lt]}`{arity}";
        }

        return string.Join('.', parts);
    }

    public static string StripGenericArgs(string fullType)
    {
        if (!fullType.Contains('<'))
            return fullType;

        var parts = SplitSegments(fullType);
        for (var i = 0; i < parts.Count; i++)
        {
            var lt = parts[i].IndexOf('<');
            if (lt >= 0)
                parts[i] = parts[i][..lt];
        }

        return string.Join('.', parts);
    }

    public static (string Namespace, string Name, int Arity) SplitGenericArity(string fullType)
    {
        var parts = SplitSegments(fullType);
        var last = parts[^1];
        var ns = parts.Count > 1 ? string.Join('.', parts.GetRange(0, parts.Count - 1)) : "";

        var lt = last.IndexOf('<');
        if (lt < 0)
            return (ns, last, 0);

        var gt = last.LastIndexOf('>');
        var arity = gt > lt ? CountTypeParameters(last.AsSpan(lt + 1, gt - lt - 1)) : 0;
        return (ns, last[..lt], arity);
    }

    public static bool TryParseNativeMethodName(string rawName, out string typeName, out string methodName)
    {
        var sep = rawName.IndexOf("$$", StringComparison.Ordinal);
        if (sep <= 0)
        {
            typeName = "";
            methodName = "";
            return false;
        }

        typeName = StripGenericArgs(rawName[..sep]);
        methodName = StripGenericArgs(rawName[(sep + 2)..]);

        // Strip IDA collision address suffixes such as Foo$$Bar_6447405072
        var us = methodName.LastIndexOf('_');
        if (us > 0 && long.TryParse(methodName[(us + 1)..], out _))
            methodName = methodName[..us];

        return true;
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

    private static List<string> SplitSegments(string fullType)
    {
        var result = new List<string>();
        var depth = 0;
        var start = 0;
        for (var i = 0; i < fullType.Length; i++)
        {
            switch (fullType[i])
            {
                case '<':
                    depth++;
                    break;
                case '>':
                    depth--;
                    break;
                case '.' when depth == 0:
                    result.Add(fullType[start..i]);
                    start = i + 1;
                    break;
            }
        }

        result.Add(fullType[start..]);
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
}
