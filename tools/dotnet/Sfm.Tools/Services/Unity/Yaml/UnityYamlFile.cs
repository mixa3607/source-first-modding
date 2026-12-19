using System.Text;

namespace Sfm.Tools.Services.Unity.Yaml;

/// <summary>
/// Multi-document Unity YAML file (<c>.unity</c>, <c>.prefab</c>, <c>.asset</c>, <c>.mat</c>, <c>.meta</c>).
/// Preserves preamble, line endings, BOM, and verbatim text for untouched documents while exposing a
/// <c>YamlDotNet</c> DOM for inspection and edits.
/// </summary>
public sealed class UnityYamlFile
{
    private readonly List<UnityYamlDocument> _documents;

    private UnityYamlFile(
        string preamble,
        List<UnityYamlDocument> documents,
        string newLine,
        bool hasTrailingNewLine,
        bool hasBom)
    {
        Preamble = preamble;
        _documents = documents;
        NewLine = newLine;
        HasTrailingNewLine = hasTrailingNewLine;
        HasBom = hasBom;
    }

    public string Preamble { get; }

    public string NewLine { get; }

    public bool HasTrailingNewLine { get; }

    public bool HasBom { get; }

    public IReadOnlyList<UnityYamlDocument> Documents => _documents;

    public bool IsModified => _documents.Any(d => d.IsDirty);

    public static bool TryLoad(
        string filePath,
        out UnityYamlFile? file,
        Func<string, bool>? skipHeaderPredicate = null)
    {
        if (!File.Exists(filePath))
        {
            file = null;
            return false;
        }

        using var fs = File.OpenRead(filePath);
        var headerBuf = new byte[256];
        var headerRead = fs.ReadAtLeast(headerBuf, headerBuf.Length, throwOnEndOfStream: false);
        var headerSpan = headerBuf.AsSpan(0, headerRead);

        if (!IsYamlTextHeader(headerSpan[..Math.Min(headerRead, 64)]))
        {
            file = null;
            return false;
        }

        if (skipHeaderPredicate is not null)
        {
            var asciiHeader = Encoding.ASCII.GetString(StripUtf8Bom(headerSpan));
            if (skipHeaderPredicate(asciiHeader))
            {
                file = null;
                return false;
            }
        }

        byte[] allBytes;
        if (headerRead < headerBuf.Length)
        {
            allBytes = headerBuf[..headerRead];
        }
        else
        {
            using var ms = new MemoryStream((int)Math.Min(Math.Max(fs.Length, headerRead), int.MaxValue));
            ms.Write(headerBuf, 0, headerRead);
            fs.CopyTo(ms);
            allBytes = ms.ToArray();
        }

        var hasBom = allBytes.Length >= 3 && allBytes[0] == 0xEF && allBytes[1] == 0xBB && allBytes[2] == 0xBF;
        var text = hasBom
            ? Encoding.UTF8.GetString(allBytes, 3, allBytes.Length - 3)
            : Encoding.UTF8.GetString(allBytes);

        file = Parse(text, hasBom);
        return true;
    }

    public static UnityYamlFile Parse(string text, bool hasBom = false)
    {
        if (text.Length > 0 && text[0] == '\uFEFF')
        {
            hasBom = true;
            text = text[1..];
        }

        var newLine = text.Contains("\r\n", StringComparison.Ordinal) ? "\r\n" : "\n";
        var hasTrailingNewLine = text.EndsWith('\n');

        if (text.Length == 0)
            return new UnityYamlFile(string.Empty, [], newLine, false, hasBom);

        var lines = SplitLines(text);
        var headerMatches = new List<(int LineIndex, string RawHeader, int ClassId, long FileId)>();

        for (var i = 0; i < lines.Count; i++)
        {
            if (lines[i].StartsWith("---", StringComparison.Ordinal) &&
                UnityYamlParser.TryParseDocumentHeader(lines[i], out var classId, out var fileId))
            {
                headerMatches.Add((i, lines[i], classId, fileId));
            }
        }

        if (headerMatches.Count == 0)
        {
            var isPreambleOnly = lines.All(l =>
                string.IsNullOrWhiteSpace(l) ||
                l.StartsWith("%YAML", StringComparison.Ordinal) ||
                l.StartsWith("%TAG", StringComparison.Ordinal));

            if (isPreambleOnly)
                return new UnityYamlFile(string.Join(newLine, lines), [], newLine, hasTrailingNewLine, hasBom);

            return new UnityYamlFile(
                string.Empty,
                [new UnityYamlDocument(rawHeader: null, rawBody: string.Join(newLine, lines), lineStart: 1, lineEnd: Math.Max(1, lines.Count))],
                newLine,
                hasTrailingNewLine,
                hasBom);
        }

        var firstHeaderLine = headerMatches[0].LineIndex;
        var preamble = firstHeaderLine > 0
            ? string.Join(newLine, lines.GetRange(0, firstHeaderLine))
            : string.Empty;

        var docs = new List<UnityYamlDocument>(headerMatches.Count);
        for (var i = 0; i < headerMatches.Count; i++)
        {
            var (headerLineIndex, rawHeader, classId, fileId) = headerMatches[i];
            var bodyStart = headerLineIndex + 1;
            var bodyEnd = i + 1 < headerMatches.Count ? headerMatches[i + 1].LineIndex : lines.Count;
            var rawBody = bodyEnd > bodyStart
                ? string.Join(newLine, lines.GetRange(bodyStart, bodyEnd - bodyStart))
                : null;

            docs.Add(new UnityYamlDocument(rawHeader, rawBody, classId, fileId, lineStart: headerLineIndex + 1, lineEnd: bodyEnd));
        }

        return new UnityYamlFile(preamble, docs, newLine, hasTrailingNewLine, hasBom);
    }

    public string ToYamlString()
    {
        var sb = new StringBuilder();
        var hasContent = false;

        if (Preamble.Length > 0)
        {
            sb.Append(Preamble);
            hasContent = true;
        }

        foreach (var doc in _documents)
        {
            if (doc.RawHeader is not null)
            {
                if (hasContent)
                    sb.Append(NewLine);
                sb.Append(doc.RawHeader);
                hasContent = true;
            }

            var body = doc.RenderBody(NewLine);
            if (body is not null)
            {
                if (hasContent)
                    sb.Append(NewLine);
                sb.Append(body);
                hasContent = true;
            }
        }

        if (hasContent && HasTrailingNewLine)
            sb.Append(NewLine);

        return sb.ToString();
    }

    private static ReadOnlySpan<byte> StripUtf8Bom(ReadOnlySpan<byte> span) =>
        span.Length >= 3 && span[0] == 0xEF && span[1] == 0xBB && span[2] == 0xBF
            ? span[3..]
            : span;

    private static bool IsYamlTextHeader(ReadOnlySpan<byte> rawHeader)
    {
        var span = StripUtf8Bom(rawHeader);
        if (span.Length == 0)
            return true;

        if (span.IndexOf((byte)0) >= 0)
            return false;

        var prefix = Encoding.ASCII.GetString(span);
        if (prefix.StartsWith("%YAML", StringComparison.Ordinal) ||
            prefix.StartsWith("fileFormatVersion:", StringComparison.Ordinal) ||
            prefix.StartsWith("--- !u!", StringComparison.Ordinal))
        {
            return true;
        }

        foreach (var b in span)
        {
            if (b < 0x20 && b is not ((byte)'\t' or (byte)'\r' or (byte)'\n'))
                return false;
        }

        return true;
    }

    internal static List<string> SplitLines(string text)
    {
        var lines = new List<string>();
        var start = 0;
        while (start < text.Length)
        {
            var lf = text.IndexOf('\n', start);
            if (lf < 0)
            {
                lines.Add(text[start..]);
                break;
            }

            var lineEnd = lf > start && text[lf - 1] == '\r' ? lf - 1 : lf;
            lines.Add(text[start..lineEnd]);
            start = lf + 1;
        }

        return lines;
    }
}
