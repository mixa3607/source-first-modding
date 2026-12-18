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

    internal UnityYamlDocument(string? rawHeader, string? rawBody)
    {
        RawHeader = rawHeader;
        RawBody = rawBody;
    }

    internal string? RawHeader { get; }

    public string? RawBody { get; }

    public bool IsParsed => _root is not null;

    public bool IsDirty { get; private set; }

    public YamlMappingNode Root => _root ??= UnityYamlParser.ParseBody(RawBody ?? string.Empty);

    public bool RawBodyMayContain(params ReadOnlySpan<string> needles)
    {
        if (RawBody is null || IsDirty)
            return true;

        foreach (var needle in needles)
        {
            if (RawBody.Contains(needle, StringComparison.Ordinal))
                return true;
        }

        return false;
    }

    public bool RawBodyMayContainAny(SearchValues<string> needles) =>
        RawBody is null || IsDirty || RawBody.AsSpan().ContainsAny(needles);

    public void MarkDirty() => IsDirty = true;

    public IEnumerable<UnityObjectRefMatch> FindObjectRefs() => UnityObjectRef.FindAll(Root);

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
