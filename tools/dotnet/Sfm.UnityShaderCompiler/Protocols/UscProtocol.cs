using System.Globalization;
using Sfm.UnityShaderCompiler.Wire;

namespace Sfm.UnityShaderCompiler.Protocols;

/// <summary>
/// Unified UnityShaderCompiler protocol implementation parameterized by <see cref="UscDetectedProtocol"/>
/// over <see cref="IUscWire"/> (supporting AsciiV1, Binary32, and Binary64 across Unity 2017.4–6000.x).
/// </summary>
internal sealed class UscProtocol(IUscWire wire, UscDetectedProtocol detected) : IUscProtocol
{
    private readonly IUscWire _wire = wire;
    private readonly UscDetectedProtocol _detected = detected;

    public string ProtocolName => _detected.Kind switch
    {
        UscProtocolKind.AsciiV1 => $"AsciiV1 (platforms={_detected.PlatformCount})",
        UscProtocolKind.Binary32 => $"Binary32 (platforms={_detected.PlatformCount}, cachingPP={_detected.HasCachingPreprocessor})",
        UscProtocolKind.Binary64 =>
            $"Binary64 (platforms={_detected.PlatformCount}, name={(_detected.HasCompileShaderName ? 1 : 0)}, " +
            $"flags={(_detected.Has64BitCompileFlags ? 64 : 32)}, pruned={(_detected.HasKeywordsPrunedAndUsed ? 1 : 0)}, " +
            $"defines={(_detected.HasPreprocessDefines ? 1 : 0)}, tc={(_detected.HasCompileInjectedCodeAndToolchain ? 1 : 0)}, " +
            $"v6bind={(_detected.UseV6BindingTuples ? 1 : 0)})",
        _ => _detected.Kind.ToString(),
    };

    public bool DefaultLightmapRgbM => _detected.Kind != UscProtocolKind.Binary64;

    public void Handshake()
    {
        if (_detected.Kind == UscProtocolKind.AsciiV1)
            return;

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
        if (_detected.Kind != UscProtocolKind.AsciiV1)
        {
            _wire.WriteInt(packageRedirects.Count);
            foreach (var kv in packageRedirects)
            {
                _wire.WriteString(kv.Key);
                _wire.WriteString(kv.Value);
            }
        }

        _wire.WriteString(yamlConfig);
        _wire.Flush();

        var is64 = _detected.Kind == UscProtocolKind.Binary64;
        var supportedMask = is64 ? _wire.ReadUInt() : unchecked((uint)_wire.ReadInt());
        var platforms = new List<UscPlatformInfo>(_detected.PlatformCount);
        for (var i = 0; i < _detected.PlatformCount; i++)
        {
            var caps = is64 ? _wire.ReadUInt64() : _wire.ReadUInt();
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
        WritePreprocessRequest(source, includeBaseDir, relFilePath, buildPlatform);
        _wire.Flush();

        var snippets = new List<UscSnippet>();
        var errors = new List<UscError>();
        var is64 = _detected.Kind == UscProtocolKind.Binary64;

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
                    snippets.Add(new UscSnippet(snippetId, _wire.ReadString()));
                    break;
                }

                case "includes:" or "filepaths:" when _detected.Kind != UscProtocolKind.AsciiV1:
                {
                    var count = int.Parse(tokens[1], CultureInfo.InvariantCulture);
                    for (var i = 0; i < count; i++)
                        _ = _wire.ReadString();
                    break;
                }

                case "keywordsUser:" or "keywordsUserGlobal:" or "keywordsUserLocal:" or "keywordsBuiltin:":
                {
                    var count = int.Parse(tokens[3], CultureInfo.InvariantCulture);
                    for (var i = 0; i < count; i++)
                        _ = _wire.ReadString();
                    break;
                }

                case "keywordsPruned:" when _detected.HasKeywordsPrunedAndUsed:
                {
                    _ = _wire.ReadString();
                    break;
                }

                case "keywordsEnd:":
                {
                    DrainKeywordsEnd(is64);
                    break;
                }

                case "err:":
                {
                    _ = _wire.ReadString(); // file
                    errors.Add(UscResponseParser.ParseErrorLine(line, _wire.ReadString()));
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
        WriteCompileSnippetRequest(snippetBody, stage, platformKeywords, userKeywords, includeBaseDir, relFilePath, platform);
        _wire.Flush();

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
                var err = UscResponseParser.ParseErrorLine(line, _wire.ReadString());
                result.Errors.Add(err.Line > 0 ? $"L{err.Line}: {err.Message}" : err.Message);
                continue;
            }

            if (head is "cb:" or "const:" or "specconst:" or "cbbind:" or "texbind:" or "input:" or "sampler:" or "uavbind:" or "bufferbind:" or "stats:")
            {
                if (_detected.UseV6BindingTuples)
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
        _wire.Flush();
    }

    private void WritePreprocessRequest(string source, string includeBaseDir, string relFilePath, UscPlatform buildPlatform)
    {
        _wire.WriteString("c:preprocess");
        _wire.WriteString(source);
        _wire.WriteString(includeBaseDir);
        if (_detected.Kind == UscProtocolKind.AsciiV1)
        {
            _wire.WriteBool(false); // surfaceOnly
            return;
        }

        _wire.WriteString(relFilePath);
        _wire.WriteBool(false); // surfaceOnly
        if (_detected.HasCachingPreprocessor)
            _wire.WriteBool(false); // cachingPP
        _wire.WriteUInt((uint)buildPlatform);
        if (_detected.Kind == UscProtocolKind.Binary64)
            _wire.WriteUInt(uint.MaxValue); // validAPIs
        if (_detected.HasPreprocessDefines)
            _wire.WriteStringList([]); // defines
        _wire.WriteStringList([]); // platformKeywords
        _wire.WriteStringList([]); // disabledKeywords
    }

    private void WriteCompileSnippetRequest(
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

        if (_detected.Kind == UscProtocolKind.AsciiV1)
        {
            _wire.WriteInt(platformKeywords.Count);
            _wire.WriteInt(userKeywords.Count);
            foreach (var kw in platformKeywords)
                _wire.WriteString(kw);
            foreach (var kw in userKeywords)
                _wire.WriteString(kw);
            _wire.WriteUInt(0); // compileFlags
            _wire.WriteInt((int)UscSourceLanguage.Cg);
            _wire.WriteInt((int)stage);
            _wire.WriteInt((int)platform);
            _wire.WriteUInt(0); // requirements
            _wire.WriteInt(0); // hardwareTier
            _wire.WriteInt(0); // startLine
            return;
        }

        _wire.WriteString(relFilePath);
        if (_detected.HasCompileShaderName)
            _wire.WriteString(string.Empty); // shaderName
        _wire.WriteString("0"); // passName
        if (_detected.HasCachingPreprocessor)
            _wire.WriteBool(false); // cachingPP
        _wire.WriteBool(false); // ppOnly
        _wire.WriteBool(false); // stripLineDirectives
        _wire.WriteUInt(0); // buildPlatform
        _wire.WriteInt(0); // rsLen
        _wire.WriteStringList(platformKeywords);
        _wire.WriteStringList(userKeywords);
        _wire.WriteStringList([]); // dynamicBranchKeywords / disabledKeywords
        if (_detected.Kind == UscProtocolKind.Binary64)
            _wire.WriteUInt(0); // convertDynamicBranchingToStatic
        if (_detected.HasCompileInjectedCodeAndToolchain)
            _wire.WriteString(string.Empty); // injectedCode
        if (_detected.Has64BitCompileFlags)
            _wire.WriteUInt64(0); // flags (64-bit)
        else
            _wire.WriteUInt(0); // flags (32-bit)
        _wire.WriteInt((int)UscSourceLanguage.Cg);
        _wire.WriteInt((int)stage);
        _wire.WriteInt((int)platform);
        if (_detected.Kind == UscProtocolKind.Binary64)
            _wire.WriteUInt64(0); // requirements (64-bit)
        else
            _wire.WriteUInt(0); // requirements (32-bit)
        _wire.WriteInt(0); // mask
        _wire.WriteInt(0); // startLine
        if (_detected.HasCompileInjectedCodeAndToolchain)
            _wire.WriteUInt((uint)UscToolchain.Default);
    }

    private void DrainKeywordsEnd(bool is64)
    {
        _ = _wire.ReadString(); // alwaysIncludedUser / multi_compile keywords
        if (is64)
            _ = _wire.ReadString(); // dynamic_branch keywords
        _ = _wire.ReadString(); // builtin keywords

        if (is64)
        {
            _ = _wire.ReadUInt64(); // baseRequirements
            var overrideCount = _wire.ReadUInt();
            for (uint i = 0; i < overrideCount; i++)
            {
                _ = _wire.ReadString(); // keywordName
                _ = _wire.ReadUInt64(); // overrideRequirements
            }
        }
        else
        {
            _ = _wire.ReadUInt(); // baseRequirements
            var overrideCount = _wire.ReadInt();
            for (var i = 0; i < overrideCount; i++)
            {
                _ = _wire.ReadString(); // keywordName
                _ = _wire.ReadUInt(); // overrideRequirements
            }
        }

        if (_detected.HasKeywordsPrunedAndUsed)
            _ = _wire.ReadString(); // usedKeywords
    }
}
