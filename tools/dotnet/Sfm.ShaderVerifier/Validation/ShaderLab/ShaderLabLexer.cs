using System.Text;
using System.Text.RegularExpressions;

namespace Sfm.ShaderVerifier.Validation.ShaderLab;

internal enum ShaderLabTokenKind
{
    Word,
    String,
    BracketRef,
    LBrace,
    RBrace,
    Comma,
    Equals,
    SurfacePragma,
}

internal readonly record struct ShaderLabToken(ShaderLabTokenKind Kind, string Value)
{
    public bool IsWord(string expected) =>
        Kind == ShaderLabTokenKind.Word && Value.Equals(expected, StringComparison.OrdinalIgnoreCase);
}

internal static class ShaderLabLexer
{
    private static readonly Regex CommentsRegex = new(
        @"""(?:\\.|[^""\\])*""|//[^\r\n]*|/\*[\s\S]*?\*/",
        RegexOptions.Compiled);

    private static readonly Regex PropertiesHeaderRegex = new(
        @"\bProperties\s*\{",
        RegexOptions.Compiled);

    internal static string StripComments(string source) =>
        CommentsRegex.Replace(source, static match =>
            match.Value[0] == '"'
                ? match.Value
                : match.Value.StartsWith("/*", StringComparison.Ordinal)
                    ? " "
                    : string.Empty);

    internal static string? ExtractPropertiesBlock(string uncommentedSource)
    {
        var match = PropertiesHeaderRegex.Match(uncommentedSource);
        if (!match.Success)
            return null;

        var start = match.Index + match.Length;
        var depth = 1;
        var inString = false;
        for (var i = start; i < uncommentedSource.Length; i++)
        {
            var c = uncommentedSource[i];
            if (inString)
            {
                if (c == '\\' && i + 1 < uncommentedSource.Length)
                    i++;
                else if (c == '"')
                    inString = false;
                continue;
            }

            if (c == '"')
            {
                inString = true;
            }
            else if (c == '{')
            {
                depth++;
            }
            else if (c == '}')
            {
                depth--;
                if (depth == 0)
                    return uncommentedSource[start..i];
            }
        }

        return null;
    }

    internal static List<ShaderLabToken> Tokenize(string source)
    {
        var tokens = new List<ShaderLabToken>();
        var i = 0;
        var len = source.Length;

        while (i < len)
        {
            var c = source[i];
            if (char.IsWhiteSpace(c))
            {
                i++;
                continue;
            }

            if (c == '{')
            {
                tokens.Add(new ShaderLabToken(ShaderLabTokenKind.LBrace, "{"));
                i++;
                continue;
            }

            if (c == '}')
            {
                tokens.Add(new ShaderLabToken(ShaderLabTokenKind.RBrace, "}"));
                i++;
                continue;
            }

            if (c == ',')
            {
                tokens.Add(new ShaderLabToken(ShaderLabTokenKind.Comma, ","));
                i++;
                continue;
            }

            if (c == '=')
            {
                tokens.Add(new ShaderLabToken(ShaderLabTokenKind.Equals, "="));
                i++;
                continue;
            }

            if (c == '"')
            {
                var sb = new StringBuilder();
                i++;
                while (i < len && source[i] != '"')
                {
                    if (source[i] == '\\' && i + 1 < len)
                    {
                        sb.Append(source[i + 1]);
                        i += 2;
                    }
                    else
                    {
                        sb.Append(source[i]);
                        i++;
                    }
                }

                if (i < len)
                    i++;
                tokens.Add(new ShaderLabToken(ShaderLabTokenKind.String, sb.ToString()));
                continue;
            }

            if (c == '[')
            {
                var closeIdx = source.IndexOf(']', i + 1);
                if (closeIdx < 0)
                    closeIdx = len;
                var inner = source[(i + 1)..closeIdx].Trim();
                tokens.Add(new ShaderLabToken(ShaderLabTokenKind.BracketRef, inner));
                i = closeIdx < len ? closeIdx + 1 : len;
                continue;
            }

            var start = i;
            while (i < len && !char.IsWhiteSpace(source[i]) &&
                   source[i] is not '{' and not '}' and not ',' and not '=' and not '"' and not '[' and not ']')
            {
                i++;
            }

            var word = source[start..i];
            if (TryGetProgramBlockEndKeyword(word, out var endKeyword, out var allowSurfacePragma))
            {
                var endPos = FindWholeWord(source, i, endKeyword);
                var bodyEnd = endPos >= 0 ? endPos : len;
                if (allowSurfacePragma)
                {
                    var pragma = TryExtractSurfacePragma(source.AsSpan(i, bodyEnd - i));
                    if (pragma is not null)
                        tokens.Add(new ShaderLabToken(ShaderLabTokenKind.SurfacePragma, pragma));
                }

                i = endPos >= 0 ? endPos + endKeyword.Length : len;
                continue;
            }

            tokens.Add(new ShaderLabToken(ShaderLabTokenKind.Word, word));
        }

        return tokens;
    }

    private static bool TryGetProgramBlockEndKeyword(string word, out string endKeyword, out bool allowSurfacePragma)
    {
        if (word.Equals("CGPROGRAM", StringComparison.OrdinalIgnoreCase))
        {
            endKeyword = "ENDCG";
            allowSurfacePragma = true;
            return true;
        }

        if (word.Equals("HLSLPROGRAM", StringComparison.OrdinalIgnoreCase))
        {
            endKeyword = "ENDHLSL";
            allowSurfacePragma = true;
            return true;
        }

        if (word.Equals("CGINCLUDE", StringComparison.OrdinalIgnoreCase))
        {
            endKeyword = "ENDCG";
            allowSurfacePragma = false;
            return true;
        }

        if (word.Equals("HLSLINCLUDE", StringComparison.OrdinalIgnoreCase))
        {
            endKeyword = "ENDHLSL";
            allowSurfacePragma = false;
            return true;
        }

        if (word.Equals("GLSLPROGRAM", StringComparison.OrdinalIgnoreCase) ||
            word.Equals("GLSLINCLUDE", StringComparison.OrdinalIgnoreCase))
        {
            endKeyword = "ENDGLSL";
            allowSurfacePragma = false;
            return true;
        }

        endKeyword = string.Empty;
        allowSurfacePragma = false;
        return false;
    }

    private static int FindWholeWord(string source, int startIndex, string keyword)
    {
        var idx = startIndex;
        while (idx <= source.Length - keyword.Length)
        {
            var found = source.IndexOf(keyword, idx, StringComparison.OrdinalIgnoreCase);
            if (found < 0)
                return -1;

            var beforeOk = found == 0 || !IsIdentChar(source[found - 1]);
            var afterPos = found + keyword.Length;
            var afterOk = afterPos >= source.Length || !IsIdentChar(source[afterPos]);
            if (beforeOk && afterOk)
                return found;

            idx = found + 1;
        }

        return -1;
    }

    private static bool IsIdentChar(char c) => char.IsLetterOrDigit(c) || c == '_';

    private static string? TryExtractSurfacePragma(ReadOnlySpan<char> programBody)
    {
        var logicalLine = new StringBuilder();
        var lineStart = 0;
        while (lineStart < programBody.Length)
        {
            var nlRel = programBody[lineStart..].IndexOfAny('\r', '\n');
            var lineEnd = nlRel >= 0 ? lineStart + nlRel : programBody.Length;
            var segment = programBody[lineStart..lineEnd];

            var nextLineStart = lineEnd;
            if (nextLineStart < programBody.Length)
            {
                if (programBody[nextLineStart] == '\r' &&
                    nextLineStart + 1 < programBody.Length &&
                    programBody[nextLineStart + 1] == '\n')
                {
                    nextLineStart += 2;
                }
                else
                {
                    nextLineStart++;
                }
            }

            var trimmedEnd = segment.TrimEnd(" \t");
            if (trimmedEnd.Length > 0 && trimmedEnd[^1] == '\\')
            {
                logicalLine.Append(trimmedEnd[..^1]);
                logicalLine.Append(' ');
                lineStart = nextLineStart;
                continue;
            }

            ReadOnlySpan<char> line;
            if (logicalLine.Length > 0)
            {
                logicalLine.Append(segment);
                line = logicalLine.ToString().AsSpan().Trim();
                logicalLine.Clear();
            }
            else
            {
                line = segment.Trim();
            }

            if (TryParseSurfacePragmaLine(line, out var pragmaArgs))
                return pragmaArgs;

            lineStart = nextLineStart;
        }

        if (logicalLine.Length > 0 &&
            TryParseSurfacePragmaLine(logicalLine.ToString().AsSpan().Trim(), out var trailingArgs))
        {
            return trailingArgs;
        }

        return null;
    }

    private static bool TryParseSurfacePragmaLine(ReadOnlySpan<char> line, out string pragmaArgs)
    {
        pragmaArgs = string.Empty;
        if (line.IsEmpty || line[0] != '#')
            return false;

        var afterHash = line[1..].TrimStart();
        if (!afterHash.StartsWith("pragma", StringComparison.OrdinalIgnoreCase) ||
            afterHash.Length <= 6 || !char.IsWhiteSpace(afterHash[6]))
        {
            return false;
        }

        var afterPragma = afterHash[6..].TrimStart();
        if (!afterPragma.StartsWith("surface", StringComparison.OrdinalIgnoreCase) ||
            (afterPragma.Length > 7 && !char.IsWhiteSpace(afterPragma[7])))
        {
            return false;
        }

        pragmaArgs = afterPragma[7..].Trim().ToString();
        return true;
    }
}
