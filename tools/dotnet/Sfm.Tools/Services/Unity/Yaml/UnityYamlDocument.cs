using System.Buffers;
using YamlDotNet.RepresentationModel;

namespace Sfm.Tools.Services.Unity.Yaml;

/// <summary>
/// Single Unity YAML document (either preceded by <c>--- !u!&lt;ClassId&gt; &amp;&lt;FileId&gt;</c>
/// or a headerless file like <c>.meta</c>). Untouched documents serialize back verbatim.
/// </summary>
public sealed class UnityYamlDocument
{
    private YamlMappingNode? _root;
    private string? _unityType;

    internal UnityYamlDocument(
        string? rawHeader,
        string? rawBody,
        int? classId = null,
        long? fileId = null,
        int lineStart = 1,
        int lineEnd = 1)
    {
        RawHeader = rawHeader;
        RawBody = rawBody;
        ClassId = classId;
        FileId = fileId;
        LineStart = lineStart;
        LineEnd = lineEnd;
    }

    internal string? RawHeader { get; }

    public string? RawBody { get; }

    public int? ClassId { get; }

    public long? FileId { get; }

    public int LineStart { get; }

    public int LineEnd { get; }

    public string UnityType => _unityType ??= ExtractUnityType(RawBody);

    public bool IsParsed => _root is not null;

    public bool IsDirty { get; private set; }

    public YamlMappingNode Root => _root ??= UnityYamlParser.ParseBody(RawBody ?? string.Empty);

    public YamlMappingNode ParseRootUncached() => UnityYamlParser.ParseBody(RawBody ?? string.Empty);

    public bool RawBodyMayContainAny(SearchValues<string> needles) =>
        RawBody is null || IsDirty || RawBody.AsSpan().ContainsAny(needles);

    public void MarkDirty() => IsDirty = true;

    public IEnumerable<UnityObjectRefMatch> FindObjectRefs() => UnityObjectRef.FindAll(Root);

    private static string ExtractUnityType(string? rawBody)
    {
        if (string.IsNullOrEmpty(rawBody))
            return "Unknown";

        var span = rawBody.AsSpan();
        while (span.Length > 0)
        {
            var nl = span.IndexOf('\n');
            ReadOnlySpan<char> line;
            if (nl < 0)
            {
                line = span;
                span = default;
            }
            else
            {
                line = nl > 0 && span[nl - 1] == '\r' ? span[..(nl - 1)] : span[..nl];
                span = span[(nl + 1)..];
            }

            if (line.Length > 0 && line[0] is not (' ' or '\t' or '#'))
            {
                var colon = line.IndexOf(':');
                if (colon > 0)
                    return line[..colon].Trim().ToString();
            }
        }

        return "Unknown";
    }

    internal string? RenderBody(string newLine)
    {
        if (!IsDirty)
            return RawBody;

        var emitted = UnityYamlEmitter.EmitNode(Root);
        if (emitted.Length == 0)
            return null;

        return newLine != "\n"
            ? emitted.Replace("\n", newLine, StringComparison.Ordinal)
            : emitted;
    }
}
