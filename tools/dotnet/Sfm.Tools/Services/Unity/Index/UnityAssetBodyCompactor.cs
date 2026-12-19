using System.Text.RegularExpressions;

namespace Sfm.Tools.Services.Unity.Index;

internal static partial class UnityAssetBodyCompactor
{
    public static readonly HashSet<string> NoiseComponentTypes = new(StringComparer.Ordinal)
    {
        "GameObject",
        "Transform",
        "RectTransform",
        "ParticleSystem",
        "ParticleSystemRenderer",
        "MeshFilter",
        "MeshRenderer",
        "LODGroup",
        "BoxCollider",
        "MeshCollider",
        "SphereCollider",
        "CapsuleCollider",
        "CanvasRenderer",
        "LightingDataAsset",
        "LightProbes",
        "Avatar",
    };

    public static readonly HashSet<string> Es3TruncatedSubblocks = new(StringComparer.Ordinal)
    {
        "idRef",
        "_Keys",
        "_Values",
        "prefabs",
    };

    private static readonly HashSet<string> TruncatedSubblocks = new(StringComparer.Ordinal)
    {
        "m_GlyphTable",
        "m_CharacterTable",
        "m_UsedGlyphRects",
        "m_FreeGlyphRects",
        "m_GlyphInfoList",
    };

    [GeneratedRegex(@"^(\s*)([A-Za-z0-9_.@-]+|-\s*[A-Za-z0-9_.@-]+)\s*:(.*)$")]
    private static partial Regex KeyValueLineRegex();

    public static bool IsEs3ReferenceManager(string? scriptName) =>
        scriptName is not null && scriptName.EndsWith("ES3ReferenceMgr", StringComparison.Ordinal);

    public static string? Compact(string? rawBody, int docLineStart, string unityType, string? scriptName)
    {
        if (NoiseComponentTypes.Contains(unityType))
            return null;

        if (string.IsNullOrEmpty(rawBody))
            return string.Empty;

        var isEs3 = IsEs3ReferenceManager(scriptName);
        var docLines = SplitLines(rawBody);
        var outLines = new List<string>(Math.Min(docLines.Count, 256));

        int? skipIndent = null;
        var skipCount = 0;
        var skipStart = 0;

        int? blockIndent = null;
        var blockStart = 0;
        var blockLines = new List<string>();

        void FlushSkip(int endLine)
        {
            if (skipIndent is { } si && skipCount > 0)
            {
                var pad = new string(' ', si + 2);
                outLines.Add($"{pad}# [truncated {skipCount} lines; see source lines {skipStart}..{endLine}]");
            }

            skipIndent = null;
            skipCount = 0;
        }

        void FlushBlock(int endLine)
        {
            if (blockIndent is not { } bi)
                return;

            if (blockLines.Count > 250)
            {
                for (var i = 0; i < 12; i++)
                    outLines.Add(blockLines[i]);
                var pad = new string(' ', bi + 2);
                outLines.Add($"{pad}# [truncated {blockLines.Count - 12} lines; see source lines {blockStart + 12}..{endLine}]");
            }
            else
            {
                outLines.AddRange(blockLines);
            }

            blockIndent = null;
            blockLines.Clear();
        }

        for (var idx = 0; idx < docLines.Count; idx++)
        {
            var line = docLines[idx];
            var absLine = docLineStart + idx + 1;
            var indent = CountLeadingSpaces(line);
            var stripped = line.AsSpan(indent);

            if (skipIndent is { } si)
            {
                if (stripped.Length == 0 || indent > si || (indent == si && stripped[0] == '-'))
                {
                    skipCount++;
                    continue;
                }

                FlushSkip(absLine - 1);
            }

            if (blockIndent is { } bi)
            {
                if (stripped.Length == 0 || indent > bi || (indent == bi && stripped[0] == '-'))
                {
                    blockLines.Add(line);
                    continue;
                }

                FlushBlock(absLine - 1);
            }

            var match = KeyValueLineRegex().Match(line);
            if (match.Success)
            {
                var key = match.Groups[2].Value.TrimStart('-', ' ').Trim();
                var rest = match.Groups[3].Value.Trim();
                if ((isEs3 && Es3TruncatedSubblocks.Contains(key)) ||
                    (TruncatedSubblocks.Contains(key) && rest.Length == 0))
                {
                    outLines.Add(line);
                    skipIndent = indent;
                    skipCount = 0;
                    skipStart = absLine + 1;
                    continue;
                }

                if (rest.Length == 0 && indent >= 2)
                {
                    outLines.Add(line);
                    blockIndent = indent;
                    blockStart = absLine + 1;
                    blockLines.Clear();
                    continue;
                }
            }

            outLines.Add(line);
        }

        var endAbs = docLineStart + docLines.Count;
        FlushSkip(endAbs);
        FlushBlock(endAbs);

        return string.Join('\n', outLines);
    }

    private static int CountLeadingSpaces(string line)
    {
        var count = 0;
        while (count < line.Length && line[count] == ' ')
            count++;
        return count;
    }

    private static List<string> SplitLines(string text)
    {
        var lines = new List<string>();
        var start = 0;
        while (start < text.Length)
        {
            var nl = text.IndexOf('\n', start);
            if (nl < 0)
            {
                lines.Add(text[start..]);
                break;
            }

            var end = nl > start && text[nl - 1] == '\r' ? nl - 1 : nl;
            lines.Add(text[start..end]);
            start = nl + 1;
        }

        return lines;
    }
}
