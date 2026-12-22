using System.Globalization;
using Sfm.UnityShaderCompiler.Wire;

namespace Sfm.UnityShaderCompiler.Protocols;

/// <summary>
/// UnityShaderCompiler protocol v2 (32-bit capabilities/flags/requirements, cachingPP flag,
/// no UInt64 wire frames, 2 keyword strings in keywordsEnd).
/// Verified against Unity 2020.3.17f1.
/// </summary>
internal sealed class UscProtocolBinary32 : IUscProtocol
{
    private readonly BinaryUscWire _wire;
    private readonly int _platformCount;
    private readonly bool _hasCachingPreprocessor;

    public UscProtocolBinary32(UscSocketChannel channel, int platformCount, bool hasCachingPreprocessor)
    {
        _wire = new BinaryUscWire(channel);
        _platformCount = platformCount;
        _hasCachingPreprocessor = hasCachingPreprocessor;
    }

    public string ProtocolName => $"Binary32 (platforms={_platformCount}, cachingPP={_hasCachingPreprocessor})";

    public bool DefaultLightmapRgbM => true;

    public void Handshake()
    {
        var greeting = _wire.ReadString();
        if (greeting.Length > 0)
            throw new InvalidOperationException($"UnityShaderCompiler startup error: {greeting}");
    }

    public UscInitializeResult InitializeCompiler(
        IReadOnlyList<string> includePaths,
        IReadOnlyDictionary<string, string> packageRedirects,
        string yamlConfig)
    {
        _wire.WriteString("c:initializeCompiler");
        _wire.WriteStringList(includePaths);
        _wire.WriteInt(packageRedirects.Count);
        foreach (var kv in packageRedirects)
        {
            _wire.WriteString(kv.Key);
            _wire.WriteString(kv.Value);
        }

        _wire.WriteString(yamlConfig);

        var supportedMask = unchecked((uint)_wire.ReadInt());
        var platforms = new List<UscPlatformInfo>(_platformCount);
        for (var i = 0; i < _platformCount; i++)
        {
            var caps = _wire.ReadUInt();
            var version = _wire.ReadInt();
            platforms.Add(new UscPlatformInfo(i, caps, version));
        }

        return new UscInitializeResult(supportedMask, platforms);
    }

    public UscPreprocessResult Preprocess(
        string source,
        string includeBaseDir,
        string relFilePath,
        UscPlatform buildPlatform)
    {
        _wire.WriteString("c:preprocess");
        _wire.WriteString(source);
        _wire.WriteString(includeBaseDir);
        _wire.WriteString(relFilePath);
        _wire.WriteBool(false); // surfaceOnly
        if (_hasCachingPreprocessor)
            _wire.WriteBool(false); // cachingPP
        _wire.WriteUInt((uint)buildPlatform);
        _wire.WriteStringList([]); // platformKeywords
        _wire.WriteStringList([]); // disabledKeywords

        var snippets = new List<UscSnippet>();
        var errors = new List<UscError>();

        while (true)
        {
            var line = _wire.ReadString();
            var tokens = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            var head = tokens.Length > 0 ? tokens[0] : string.Empty;

            switch (head)
            {
                case "snip:":
                {
                    var snippetId = int.Parse(tokens[1], CultureInfo.InvariantCulture);
                    var body = _wire.ReadString();
                    snippets.Add(new UscSnippet(snippetId, body));
                    break;
                }

                case "includes:" or "filepaths:":
                {
                    var count = int.Parse(tokens[1], CultureInfo.InvariantCulture);
                    for (var i = 0; i < count; i++)
                        _ = _wire.ReadString();
                    break;
                }

                case "keywordsUserGlobal:" or "keywordsUserLocal:" or "keywordsBuiltin:":
                {
                    var count = int.Parse(tokens[3], CultureInfo.InvariantCulture);
                    for (var i = 0; i < count; i++)
                        _ = _wire.ReadString();
                    break;
                }

                case "keywordsEnd:":
                {
                    _ = _wire.ReadString(); // alwaysIncludedUserKeywords
                    _ = _wire.ReadString(); // builtinKeywords
                    _ = _wire.ReadUInt(); // baseRequirements (32-bit)
                    var overrideCount = _wire.ReadInt();
                    for (var i = 0; i < overrideCount; i++)
                    {
                        _ = _wire.ReadString(); // keywordName
                        _ = _wire.ReadUInt(); // overrideRequirements (32-bit)
                    }

                    break;
                }

                case "err:":
                {
                    _ = _wire.ReadString(); // file
                    var msg = _wire.ReadString();
                    errors.Add(UscResponseParser.ParseErrorLine(line, msg));
                    break;
                }

                case "shader:":
                {
                    var ok = tokens.Length > 1 && tokens[1] == "1";
                    _ = _wire.ReadString(); // preprocessedSource
                    return new UscPreprocessResult(snippets, errors, ok);
                }

                default:
                    throw new InvalidDataException($"Unexpected USC {ProtocolName} preprocess tag: '{line}'");
            }
        }
    }

    public UscCompileResult CompileSnippet(
        string snippetBody,
        UscShaderStage stage,
        IReadOnlyList<string> platformKeywords,
        IReadOnlyList<string> userKeywords,
        string includeBaseDir,
        string relFilePath,
        UscPlatform platform)
    {
        _wire.WriteString("c:compileSnippet");
        _wire.WriteString(snippetBody);
        _wire.WriteString(includeBaseDir);
        _wire.WriteString(relFilePath);
        _wire.WriteString("0"); // passName
        if (_hasCachingPreprocessor)
            _wire.WriteBool(false); // cachingPP
        _wire.WriteBool(false); // ppOnly
        _wire.WriteBool(false); // stripLineDirectives
        _wire.WriteUInt(0); // buildPlatform
        _wire.WriteInt(0); // rsLen
        _wire.WriteStringList(platformKeywords);
        _wire.WriteStringList(userKeywords);
        _wire.WriteStringList([]); // disabledKeywords
        _wire.WriteUInt(0); // flags (32-bit)
        _wire.WriteInt((int)UscSourceLanguage.Cg);
        _wire.WriteInt((int)stage);
        _wire.WriteInt((int)platform);
        _wire.WriteUInt(0); // requirements (32-bit)
        _wire.WriteInt(0); // mask
        _wire.WriteInt(0); // startLine

        var result = new UscCompileResult();
        ShaderCbLayout? currentCb = null;

        while (true)
        {
            var line = _wire.ReadString();
            var spaceIdx = line.IndexOf(' ');
            var head = spaceIdx >= 0 ? line[..spaceIdx] : line;

            if (head == "err:")
            {
                _ = _wire.ReadString(); // file
                var msg = _wire.ReadString();
                var err = UscResponseParser.ParseErrorLine(line, msg);
                result.Errors.Add(err.Line > 0 ? $"L{err.Line}: {err.Message}" : err.Message);
                continue;
            }

            if (head is "cb:" or "const:" or "cbbind:" or "texbind:" or "input:" or "sampler:" or "uavbind:" or "bufferbind:" or "stats:")
            {
                UscResponseParser.ParseBindingLine(line, head, result.Bindings, ref currentCb);
                continue;
            }

            if (head == "shader:")
            {
                var parts = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                var ok = parts.Length > 1 && parts[1] == "1";
                var gpuProgramType = _wire.ReadInt();
                var blob = _wire.ReadBuffer();

                result.Ok = ok;
                result.GpuProgramType = gpuProgramType;
                if (ok)
                    result.Dxbc = UscResponseParser.ExtractDxbc(blob);
                return result;
            }

            throw new InvalidDataException($"Unexpected USC {ProtocolName} compileSnippet tag: '{line}'");
        }
    }

    public void Shutdown()
    {
        _wire.WriteString("c:shutdown");
    }
}
