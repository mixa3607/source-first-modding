using System.Text;

namespace Sfm.Tools.Services.Unity.Yaml;

/// <summary>
/// Represents a Unity YAML file (multi-document assets like <c>.unity</c>, <c>.prefab</c>, <c>.asset</c>, <c>.mat</c>
/// or single-document files like <c>.meta</c>). Preserves preamble, line endings, BOM, and verbatim text for
/// unmodified documents while exposing a <c>YamlDotNet</c> DOM for inspection and edits.
/// </summary>
public sealed class UnityYamlFile
{
    private readonly List<UnityYamlDocument> _documents;
    private bool _structureDirty;

    private UnityYamlFile(
        string preamble,
        List<UnityYamlDocument> documents,
        string newLine,
        bool hasTrailingNewLine,
        bool hasBom,
        bool isMultiDocument)
    {
        Preamble = preamble;
        _documents = documents;
        NewLine = newLine;
        HasTrailingNewLine = hasTrailingNewLine;
        HasBom = hasBom;
        IsMultiDocument = isMultiDocument;
    }

    public string Preamble { get; }

    public string NewLine { get; }

    public bool HasTrailingNewLine { get; }

    public bool HasBom { get; }

    public bool IsMultiDocument { get; }

    public IReadOnlyList<UnityYamlDocument> Documents => _documents;

    public bool IsModified => _structureDirty || _documents.Any(d => d.IsDirty);

    public static UnityYamlFile CreateEmpty(bool includeTagDirective = true, string newLine = "\n")
    {
        var preamble = includeTagDirective
            ? $"%YAML 1.1{newLine}%TAG !u! tag:unity3d.com,2011:"
            : "%YAML 1.1";

        return new UnityYamlFile(
            preamble: preamble,
            documents: [],
            newLine: newLine,
            hasTrailingNewLine: true,
            hasBom: false,
            isMultiDocument: true);
    }

    /// <summary>
    /// Fast header check to distinguish text Unity YAML assets from binary Unity serialized blobs.
    /// </summary>
    public static bool IsYamlTextFile(string filePath)
    {
        if (!File.Exists(filePath))
            return false;

        Span<byte> buf = stackalloc byte[64];
        int read;
        using (var fs = File.OpenRead(filePath))
            read = fs.Read(buf);

        return IsYamlTextHeader(buf[..read]);
    }

    public static UnityYamlFile Load(string filePath)
    {
        var bytes = File.ReadAllBytes(filePath);
        return ParseUtf8Bytes(bytes);
    }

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
        var headerRead = fs.Read(headerBuf, 0, headerBuf.Length);
        var headerSpan = headerBuf.AsSpan(0, headerRead);
        var probeLen = Math.Min(headerRead, 64);

        if (!IsYamlTextHeader(headerSpan[..probeLen]))
        {
            file = null;
            return false;
        }

        if (skipHeaderPredicate is not null)
        {
            var trimmed = StripUtf8Bom(headerSpan);
            var asciiHeader = Encoding.ASCII.GetString(trimmed);
            if (skipHeaderPredicate(asciiHeader))
            {
                file = null;
                return false;
            }
        }

        byte[] allBytes;
        if (headerRead < headerBuf.Length)
        {
            allBytes = headerRead == headerBuf.Length ? headerBuf : headerBuf[..headerRead];
        }
        else
        {
            using var ms = new MemoryStream((int)Math.Min(Math.Max(fs.Length, headerRead), int.MaxValue));
            ms.Write(headerBuf, 0, headerRead);
            fs.CopyTo(ms);
            allBytes = ms.ToArray();
        }

        file = ParseUtf8Bytes(allBytes);
        return true;
    }

    private static UnityYamlFile ParseUtf8Bytes(byte[] bytes)
    {
        var hasBom = bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF;
        var text = hasBom
            ? Encoding.UTF8.GetString(bytes, 3, bytes.Length - 3)
            : Encoding.UTF8.GetString(bytes);

        return Parse(text, hasBom);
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

        // Binary Unity serialized files contain NUL bytes in their header.
        if (span.IndexOf((byte)0) >= 0)
            return false;

        var prefix = Encoding.ASCII.GetString(span);
        if (prefix.StartsWith("%YAML", StringComparison.Ordinal) ||
            prefix.StartsWith("fileFormatVersion:", StringComparison.Ordinal) ||
            prefix.StartsWith("--- !u!", StringComparison.Ordinal))
        {
            return true;
        }

        // Reject other control bytes common in binary files while allowing tab/CR/LF.
        foreach (var b in span)
        {
            if (b < 0x20 && b is not ((byte)'\t' or (byte)'\r' or (byte)'\n'))
                return false;
        }

        return true;
    }

    public static UnityYamlFile Parse(string text, bool hasBom = false)
    {
        ArgumentNullException.ThrowIfNull(text);

        if (text.Length > 0 && text[0] == '\uFEFF')
        {
            hasBom = true;
            text = text[1..];
        }

        var newLine = text.Contains("\r\n", StringComparison.Ordinal) ? "\r\n" : "\n";
        var hasTrailingNewLine = text.EndsWith('\n');

        if (text.Length == 0)
        {
            return new UnityYamlFile(
                preamble: string.Empty,
                documents: [],
                newLine: newLine,
                hasTrailingNewLine: false,
                hasBom: hasBom,
                isMultiDocument: false);
        }

        var lines = SplitLines(text);
        var headerMatches = new List<(int LineIndex, UnityYamlDocumentHeader Header)>();

        for (var i = 0; i < lines.Count; i++)
        {
            if (lines[i].StartsWith("---", StringComparison.Ordinal) &&
                UnityYamlParser.TryParseDocumentHeader(lines[i], out var header))
            {
                headerMatches.Add((i, header));
            }
        }

        if (headerMatches.Count == 0)
        {
            // Either a preamble-only file ("%YAML 1.1\n") or a headerless single-document file (e.g., ".meta").
            var isPreambleOnly = lines.All(l =>
                string.IsNullOrWhiteSpace(l) ||
                l.StartsWith("%YAML", StringComparison.Ordinal) ||
                l.StartsWith("%TAG", StringComparison.Ordinal));

            if (isPreambleOnly)
            {
                return new UnityYamlFile(
                    preamble: string.Join(newLine, lines),
                    documents: [],
                    newLine: newLine,
                    hasTrailingNewLine: hasTrailingNewLine,
                    hasBom: hasBom,
                    isMultiDocument: true);
            }

            var rawSingle = string.Join(newLine, lines);
            return new UnityYamlFile(
                preamble: string.Empty,
                documents: [new UnityYamlDocument(header: null, rawBody: rawSingle)],
                newLine: newLine,
                hasTrailingNewLine: hasTrailingNewLine,
                hasBom: hasBom,
                isMultiDocument: false);
        }

        var firstHeaderLine = headerMatches[0].LineIndex;
        var preamble = firstHeaderLine > 0
            ? string.Join(newLine, lines.GetRange(0, firstHeaderLine))
            : string.Empty;

        var docs = new List<UnityYamlDocument>(headerMatches.Count);
        for (var i = 0; i < headerMatches.Count; i++)
        {
            var (headerLineIndex, header) = headerMatches[i];
            var bodyStart = headerLineIndex + 1;
            var bodyEnd = i + 1 < headerMatches.Count ? headerMatches[i + 1].LineIndex : lines.Count;
            var bodyCount = bodyEnd - bodyStart;
            var rawBody = bodyCount > 0
                ? string.Join(newLine, lines.GetRange(bodyStart, bodyCount))
                : null;

            docs.Add(new UnityYamlDocument(header, rawBody));
        }

        return new UnityYamlFile(
            preamble: preamble,
            documents: docs,
            newLine: newLine,
            hasTrailingNewLine: hasTrailingNewLine,
            hasBom: hasBom,
            isMultiDocument: true);
    }

    public UnityYamlDocument? FindByFileId(long fileId)
    {
        return _documents.FirstOrDefault(d => d.FileId == fileId);
    }

    public IEnumerable<UnityYamlDocument> FindByClassId(int classId)
    {
        return _documents.Where(d => d.ClassId == classId);
    }

    public IEnumerable<UnityYamlDocument> FindByRootType(string rootTypeName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(rootTypeName);
        return _documents.Where(d => string.Equals(d.PeekRootTypeName(), rootTypeName, StringComparison.Ordinal));
    }

    public void AddDocument(UnityYamlDocument document)
    {
        ArgumentNullException.ThrowIfNull(document);
        _documents.Add(document);
        _structureDirty = true;
    }

    public bool RemoveDocument(UnityYamlDocument document)
    {
        ArgumentNullException.ThrowIfNull(document);
        var removed = _documents.Remove(document);
        if (removed)
            _structureDirty = true;
        return removed;
    }

    public string ToYamlString(bool forceReemit = false)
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
            var header = doc.GetHeaderLine();
            if (header is not null)
            {
                if (hasContent)
                    sb.Append(NewLine);
                sb.Append(header);
                hasContent = true;
            }

            var body = doc.RenderBody(NewLine, forceReemit);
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

    public void Save(string filePath, bool forceReemit = false)
    {
        var content = ToYamlString(forceReemit);
        File.WriteAllText(filePath, content, HasBom ? FileOps.Utf8Bom : FileOps.Utf8NoBom);

        foreach (var doc in _documents)
            doc.CommitRenderedState(NewLine);
        _structureDirty = false;
    }

    private static List<string> SplitLines(string text)
    {
        var lines = new List<string>();
        var start = 0;
        var length = text.Length;

        while (start < length)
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
