using YamlDotNet.RepresentationModel;

namespace Sfm.Tools.Services.Unity.Yaml;

/// <summary>
/// Represents a single Unity YAML document (either an object preceded by
/// <c>--- !u!&lt;ClassId&gt; &amp;&lt;FileId&gt; [stripped]</c> or a headerless single-document file like <c>.meta</c>).
/// Parsing is lazy: untouched documents serialize back verbatim from <see cref="RawBody"/>.
/// </summary>
public sealed class UnityYamlDocument
{
    private YamlMappingNode? _root;
    private bool _headerDirty;
    private string? _rawHeader;
    private int? _classId;
    private long? _fileId;
    private bool _isStripped;
    private string? _extraHeaderTokens;

    internal UnityYamlDocument(
        UnityYamlDocumentHeader? header,
        string? rawBody)
    {
        if (header is { } h)
        {
            _rawHeader = h.RawLine;
            _classId = h.ClassId;
            _fileId = h.FileId;
            _isStripped = h.IsStripped;
            _extraHeaderTokens = h.ExtraTokens;
        }

        RawBody = rawBody;
    }

    public UnityYamlDocument(int classId, long fileId, string rootTypeName, YamlMappingNode body, bool isStripped = false)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(rootTypeName);
        ArgumentNullException.ThrowIfNull(body);

        _classId = classId;
        _fileId = fileId;
        _isStripped = isStripped;
        _headerDirty = true;

        var root = new YamlMappingNode();
        root.Children[new YamlScalarNode(rootTypeName)] = body;
        _root = root;
        RawBody = null;
        IsDirty = true;
    }

    public UnityYamlDocument(YamlMappingNode root)
    {
        ArgumentNullException.ThrowIfNull(root);

        _root = root;
        RawBody = null;
        IsDirty = true;
    }

    public bool HasHeader => _classId is not null && _fileId is not null;

    public int? ClassId
    {
        get => _classId;
        set
        {
            if (_classId == value)
                return;
            _classId = value;
            _headerDirty = true;
            IsDirty = true;
        }
    }

    public long? FileId
    {
        get => _fileId;
        set
        {
            if (_fileId == value)
                return;
            _fileId = value;
            _headerDirty = true;
            IsDirty = true;
        }
    }

    public bool IsStripped
    {
        get => _isStripped;
        set
        {
            if (_isStripped == value)
                return;
            _isStripped = value;
            _headerDirty = true;
            IsDirty = true;
        }
    }

    public string? ExtraHeaderTokens
    {
        get => _extraHeaderTokens;
        set
        {
            if (string.Equals(_extraHeaderTokens, value, StringComparison.Ordinal))
                return;
            _extraHeaderTokens = value;
            _headerDirty = true;
            IsDirty = true;
        }
    }

    public string? RawBody { get; private set; }

    public bool IsParsed => _root is not null;

    public bool IsDirty { get; private set; }

    /// <summary>
    /// Lazily parses and returns the root YAML mapping of this document.
    /// Call <see cref="MarkDirty"/> or use <see cref="EditRoot"/> / <see cref="EditBody"/> when mutating nodes.
    /// </summary>
    public YamlMappingNode Root => _root ??= UnityYamlParser.ParseBody(RawBody ?? string.Empty);

    /// <summary>
    /// For standard Unity object documents (<c>MonoBehaviour:\n  ...</c>), returns the single top-level type name
    /// (e.g. <c>MonoBehaviour</c>, <c>GameObject</c>, <c>Material</c>). Returns <c>null</c> for flat documents like <c>.meta</c>.
    /// </summary>
    public string? RootTypeName => TryGetSingleRootEntry(out var typeName, out _) ? typeName : null;

    /// <summary>
    /// For standard Unity object documents (<c>MonoBehaviour:\n  ...</c>), returns the inner mapping under
    /// <see cref="RootTypeName"/>. Returns <c>null</c> if the document does not have a single top-level object mapping.
    /// </summary>
    public YamlMappingNode? Body => TryGetSingleRootEntry(out _, out var body) ? body : null;

    /// <summary>
    /// Fast pre-filter against <see cref="RawBody"/> before lazily parsing <see cref="Root"/>.
    /// Returns <see langword="true"/> when the document has no raw text (programmatic) or has already been modified.
    /// </summary>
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

    private bool TryGetSingleRootEntry(out string? typeName, out YamlMappingNode? body)
    {
        if (!HasHeader)
        {
            typeName = null;
            body = null;
            return false;
        }

        var root = Root;
        if (root.Children.Count == 1)
        {
            var first = root.Children.First();
            if (first.Key is YamlScalarNode scalar && first.Value is YamlMappingNode mapping)
            {
                typeName = scalar.Value;
                body = mapping;
                return true;
            }
        }

        typeName = null;
        body = null;
        return false;
    }

    /// <summary>
    /// Peeks the top-level object type name directly from <see cref="RawBody"/> without invoking the YAML parser.
    /// </summary>
    public string? PeekRootTypeName()
    {
        if (_root is not null)
            return RootTypeName;

        if (!HasHeader || string.IsNullOrEmpty(RawBody))
            return null;

        var span = RawBody.AsSpan();
        var lineEnd = span.IndexOfAny('\r', '\n');
        var firstLine = (lineEnd >= 0 ? span[..lineEnd] : span).TrimEnd();
        if (firstLine.Length < 2 || firstLine[^1] != ':' || char.IsWhiteSpace(firstLine[0]))
            return null;

        var name = firstLine[..^1];
        return name.IndexOf(':') < 0 ? name.ToString() : null;
    }

    public void MarkDirty()
    {
        IsDirty = true;
    }

    /// <summary>
    /// Returns <see cref="Root"/> and marks the document dirty so mutations are emitted on save.
    /// </summary>
    public YamlMappingNode EditRoot()
    {
        var root = Root;
        IsDirty = true;
        return root;
    }

    /// <summary>
    /// Returns <see cref="Body"/> and marks the document dirty so mutations are emitted on save.
    /// Throws <see cref="InvalidOperationException"/> if the document does not have a single root type mapping.
    /// </summary>
    public YamlMappingNode EditBody()
    {
        var body = Body ?? throw new InvalidOperationException(
            $"Document '{GetHeaderLine() ?? "<headerless>"}' does not have a single top-level Unity object mapping.");
        IsDirty = true;
        return body;
    }

    /// <summary>
    /// Finds all Unity inline object references (<c>{fileID: ..., guid: ..., type: ...}</c>) in this document.
    /// </summary>
    public IEnumerable<UnityObjectRefMatch> FindObjectRefs()
    {
        return UnityObjectRef.FindAll(Root);
    }

    internal string? GetHeaderLine()
    {
        if (!HasHeader)
            return null;

        if (!_headerDirty && _rawHeader is not null)
            return _rawHeader;

        return UnityYamlParser.FormatDocumentHeader(_classId!.Value, _fileId!.Value, _isStripped, _extraHeaderTokens);
    }

    internal string? RenderBody(string newLine, bool forceReemit)
    {
        if (!forceReemit && !IsDirty)
            return RawBody;

        var emitted = UnityYamlEmitter.EmitNode(Root);
        if (emitted.Length == 0)
            return null;

        return newLine != "\n"
            ? emitted.Replace("\n", newLine, StringComparison.Ordinal)
            : emitted;
    }

    internal void CommitRenderedState(string newLine)
    {
        if (!IsDirty)
            return;

        if (HasHeader)
            _rawHeader = GetHeaderLine();
        RawBody = RenderBody(newLine, forceReemit: false);
        _headerDirty = false;
        IsDirty = false;
    }
}
