using System.Globalization;
using Sfm.UnityShaderCompiler.Wire;

namespace Sfm.UnityShaderCompiler.Protocols;

/// <summary>
/// Auto-detected schema profile for Binary v2 64-bit UnityShaderCompiler protocols
/// (Unity 2022.3, 2023.1, 2023.2, 6000.3, 6000.7 and derivatives).
/// </summary>
public sealed record UscBinary64Profile(
    int PlatformCount,
    bool HasPreprocessDefines,
    bool HasKeywordsPrunedAndUsed,
    bool HasCompileShaderName,
    bool Has64BitCompileFlags,
    bool HasCompileInjectedCodeAndToolchain,
    bool UseV6BindingTuples);

/// <summary>
/// UnityShaderCompiler protocol v2 (magic 0x0C0BD1E4, binary typed framing, startup greeting,
/// 64-bit platform capabilities and shader requirements).
/// Verified against Unity 2022.3.26f1, 2022.3.62f2, 2022.3.62f3, 2023.1.22f1,
/// 2023.2.22f1, 6000.3.30f1, and 6000.7.0f1.
/// </summary>
internal sealed class UscProtocolBinary64 : IUscProtocol
{
    private readonly BinaryUscWire _wire;
    private readonly UscBinary64Profile _profile;

    public UscProtocolBinary64(UscSocketChannel channel, UscBinary64Profile profile)
    {
        _wire = new BinaryUscWire(channel);
        _profile = profile;
    }

    public string ProtocolName =>
        $"Binary64 (platforms={_profile.PlatformCount}, name={(_profile.HasCompileShaderName ? 1 : 0)}, " +
        $"flags={(_profile.Has64BitCompileFlags ? 64 : 32)}, pruned={(_profile.HasKeywordsPrunedAndUsed ? 1 : 0)}, " +
        $"defines={(_profile.HasPreprocessDefines ? 1 : 0)}, tc={(_profile.HasCompileInjectedCodeAndToolchain ? 1 : 0)}, " +
        $"v6bind={(_profile.UseV6BindingTuples ? 1 : 0)})";

    public bool DefaultLightmapRgbM => false;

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

        var supportedMask = _wire.ReadUInt();
        var platforms = new List<UscPlatformInfo>(_profile.PlatformCount);
        for (var i = 0; i < _profile.PlatformCount; i++)
        {
            var caps = _wire.ReadUInt64();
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
        _wire.WriteUInt((uint)buildPlatform);
        _wire.WriteUInt(uint.MaxValue); // validAPIs
        if (_profile.HasPreprocessDefines)
            _wire.WriteStringList([]); // defines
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

                case "keywordsPruned:" when _profile.HasKeywordsPrunedAndUsed:
                {
                    _ = _wire.ReadString(); // always 1 string frame (empty if count == 0)
                    break;
                }

                case "keywordsEnd:":
                {
                    _ = _wire.ReadString(); // multi_compile keywords
                    _ = _wire.ReadString(); // dynamic_branch keywords
                    _ = _wire.ReadString(); // builtin keywords
                    _ = _wire.ReadUInt64(); // baseRequirements
                    var overrideCount = _wire.ReadUInt();
                    for (uint i = 0; i < overrideCount; i++)
                    {
                        _ = _wire.ReadString(); // keywordName
                        _ = _wire.ReadUInt64(); // overrideRequirements
                    }

                    if (_profile.HasKeywordsPrunedAndUsed)
                        _ = _wire.ReadString(); // usedKeywords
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
        if (_profile.HasCompileShaderName)
            _wire.WriteString(string.Empty); // shaderName
        _wire.WriteString("0"); // passName
        _wire.WriteBool(false); // ppOnly
        _wire.WriteBool(false); // stripLineDirectives
        _wire.WriteUInt(0); // buildPlatform
        _wire.WriteInt(0); // rsLen
        _wire.WriteStringList(platformKeywords);
        _wire.WriteStringList(userKeywords);
        _wire.WriteStringList([]); // dynamicBranchKeywords / disabledKeywords
        _wire.WriteUInt(0); // convertDynamicBranchingToStatic (reserved in 6000.7)
        if (_profile.HasCompileInjectedCodeAndToolchain)
            _wire.WriteString(string.Empty); // injectedCode
        if (_profile.Has64BitCompileFlags)
            _wire.WriteUInt64(0); // flags (64-bit)
        else
            _wire.WriteUInt(0); // flags (32-bit, e.g. 2023.1)
        _wire.WriteInt((int)UscSourceLanguage.Cg);
        _wire.WriteInt((int)stage);
        _wire.WriteInt((int)platform);
        _wire.WriteUInt64(0); // requirements
        _wire.WriteInt(0); // mask
        _wire.WriteInt(0); // startLine
        if (_profile.HasCompileInjectedCodeAndToolchain)
            _wire.WriteUInt((uint)UscToolchain.Default);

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

            if (head is "cb:" or "const:" or "specconst:" or "cbbind:" or "texbind:" or "input:" or "sampler:" or "uavbind:" or "bufferbind:" or "stats:")
            {
                if (_profile.UseV6BindingTuples)
                    UscResponseParser.ParseBindingLineV6(line, head, result.Bindings, ref currentCb);
                else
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
