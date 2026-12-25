using System.Globalization;
using System.Text.RegularExpressions;
using Sfm.UnityShaderCompiler.Wire;

namespace Sfm.UnityShaderCompiler.Protocols;

/// <summary>
/// Unified UnityShaderCompiler protocol implementation parameterized by <see cref="UscDetectedProtocol"/>
/// over <see cref="IUscWire"/> (supporting AsciiV1, Binary32, and Binary64 across Unity 2017.4–6000.x).
/// </summary>
internal sealed partial class UscProtocol(IUscWire wire, UscDetectedProtocol detected) : IUscProtocol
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
            $"v6bind={(_detected.UseV6BindingTuples ? 1 : 0)}, ppCompute={(_detected.HasPreprocessCompute ? 1 : 0)})",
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
        var snippetIndexById = new Dictionary<int, int>();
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
                    var snippet = ParseSnippetHeader(tokens, _wire.ReadString());
                    snippetIndexById[snippet.Id] = snippets.Count;
                    snippets.Add(snippet);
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
                    var (baseRequirements, overrideRequirements) = ReadKeywordsEnd(is64);
                    if (tokens.Length > 1 &&
                        int.TryParse(tokens[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out var snippetId) &&
                        snippetIndexById.TryGetValue(snippetId, out var idx))
                    {
                        snippets[idx] = snippets[idx] with
                        {
                            BaseRequirements = baseRequirements,
                            OverrideRequirements = overrideRequirements,
                        };
                    }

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
        UscPlatform platform,
        ulong requirements = 0,
        UscSourceLanguage sourceLanguage = UscSourceLanguage.Cg,
        ulong compileFlags = 0,
        UscGraphicsTier graphicsTier = UscGraphicsTier.Tier3,
        int startLine = 0,
        UscToolchain toolchain = UscToolchain.Default)
    {
        WriteCompileSnippetRequest(
            snippetBody,
            stage,
            platformKeywords,
            userKeywords,
            includeBaseDir,
            relFilePath,
            platform,
            requirements,
            sourceLanguage,
            compileFlags,
            graphicsTier,
            startLine,
            toolchain);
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

    public UscPreprocessComputeResult PreprocessCompute(
        string source,
        string fileName,
        IReadOnlyList<string> platformKeywords,
        UscPlatform buildPlatform = UscPlatform.D3D11)
    {
        if (!_detected.HasPreprocessCompute)
            return FallbackPreprocessCompute(source);

        _wire.WriteString("c:preprocessCompute");
        _wire.WriteString(source);
        _wire.WriteString(fileName);
        if (_detected.HasCachingPreprocessor)
            _wire.WriteBool(false); // cachingPP
        _wire.WriteUInt((uint)buildPlatform);
        if (_detected.Kind == UscProtocolKind.Binary64)
            _wire.WriteUInt(uint.MaxValue); // validAPIs
        _wire.WriteStringList(platformKeywords);
        _wire.WriteStringList([]); // disabledKeywords
        _wire.Flush();

        var kernels = new List<UscComputeKernelInfo>();
        var globalKeywordGroups = new List<string>();
        var localKeywordGroups = new List<string>();
        var overrideRequirements = new Dictionary<string, ulong>(StringComparer.Ordinal);
        var errors = new List<UscError>();
        ulong baseRequirements = 0;
        var is64 = _detected.Kind == UscProtocolKind.Binary64;

        while (true)
        {
            var line = _wire.ReadString();
            var tokens = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            var head = tokens.Length > 0 ? tokens[0] : string.Empty;

            switch (head)
            {
                case "err:":
                {
                    _ = _wire.ReadString(); // file
                    errors.Add(UscResponseParser.ParseErrorLine(line, _wire.ReadString()));
                    break;
                }

                case "includes:" or "filepaths:":
                {
                    var count = int.Parse(tokens[1], CultureInfo.InvariantCulture);
                    for (var i = 0; i < count; i++)
                        _ = _wire.ReadString();
                    break;
                }

                case "computeKeywordsUserGlobal:":
                {
                    var count = int.Parse(tokens[1], CultureInfo.InvariantCulture);
                    for (var i = 0; i < count; i++)
                        globalKeywordGroups.Add(_wire.ReadString());
                    break;
                }

                case "computeKeywordsUserLocal:":
                {
                    var count = int.Parse(tokens[1], CultureInfo.InvariantCulture);
                    for (var i = 0; i < count; i++)
                        localKeywordGroups.Add(_wire.ReadString());
                    break;
                }

                case "computeKeywordsDynamic:" when _detected.HasComputeDynamicKeywords:
                {
                    _ = _wire.ReadString();
                    break;
                }

                case "computeKeywordsNotSuitedForDynamic:" when _detected.HasComputeNotSuitedForDynamic:
                {
                    _ = _wire.ReadString();
                    break;
                }

                case "kernel:":
                {
                    var kernelName = tokens[1];
                    var macroCount = tokens.Length > 2 ? int.Parse(tokens[2], CultureInfo.InvariantCulture) : 0;
                    var macros = new Dictionary<string, string>(StringComparer.Ordinal);
                    for (var i = 0; i < macroCount; i++)
                    {
                        var macroName = _wire.ReadString();
                        var macroValue = _wire.ReadString();
                        macros[macroName] = macroValue;
                    }

                    kernels.Add(new UscComputeKernelInfo(kernelName, macros));
                    break;
                }

                case "requirements:":
                {
                    if (is64)
                    {
                        baseRequirements = _wire.ReadUInt64();
                        var overrideCount = _wire.ReadUInt();
                        for (uint i = 0; i < overrideCount; i++)
                        {
                            var keywordName = _wire.ReadString();
                            var req = _wire.ReadUInt64();
                            overrideRequirements[keywordName] = overrideRequirements.TryGetValue(keywordName, out var prev)
                                ? prev | req
                                : req;
                        }
                    }
                    else
                    {
                        baseRequirements = _wire.ReadUInt();
                        var overrideCount = _wire.ReadInt();
                        for (var i = 0; i < overrideCount; i++)
                        {
                            var keywordName = _wire.ReadString();
                            var req = _wire.ReadUInt();
                            overrideRequirements[keywordName] = overrideRequirements.TryGetValue(keywordName, out var prev)
                                ? prev | req
                                : req;
                        }
                    }

                    break;
                }

                case "endKernels:":
                {
                    var compileFlags = tokens.Length > 1
                        ? ulong.Parse(tokens[1], CultureInfo.InvariantCulture)
                        : 0UL;
                    var incCount = tokens.Length > 6
                        ? int.Parse(tokens[6], CultureInfo.InvariantCulture)
                        : 0;
                    for (var i = 0; i < incCount; i++)
                        _ = _wire.ReadString();

                    if (tokens.Length > 7)
                    {
                        var extraCount = int.Parse(tokens[7], CultureInfo.InvariantCulture);
                        for (var i = 0; i < extraCount; i++)
                            _ = _wire.ReadString();
                    }

                    var preprocessedSource = _wire.ReadString();
                    var supportedApisMask = _wire.ReadUInt();
                    var forceDxc = 0u;
                    var forceFxc = 0u;
                    if (_detected.HasComputeForceDxcFxc)
                    {
                        forceDxc = _wire.ReadUInt();
                        forceFxc = _wire.ReadUInt();
                    }

                    var hasHardError = errors.Any(e => e.Level >= (int)UscErrorSeverity.Error);
                    var ok = !hasHardError && kernels.Count > 0;
                    return new UscPreprocessComputeResult(
                        Kernels: kernels,
                        PreprocessedSource: preprocessedSource,
                        BaseRequirements: baseRequirements,
                        OverrideRequirements: overrideRequirements,
                        GlobalKeywordGroups: globalKeywordGroups,
                        LocalKeywordGroups: localKeywordGroups,
                        Errors: errors,
                        Ok: ok,
                        Supported: true,
                        SupportedApisMask: supportedApisMask,
                        ForceDxc: forceDxc,
                        ForceFxc: forceFxc,
                        CompileFlags: compileFlags);
                }

                default:
                    throw new InvalidDataException($"Unexpected USC {ProtocolName} preprocessCompute tag: '{line}'");
            }
        }
    }

    public UscCompileComputeResult CompileComputeKernel(
        string source,
        string fileName,
        string kernelName,
        IReadOnlyList<string> platformKeywords,
        IReadOnlyList<string> userKeywords,
        IReadOnlyDictionary<string, string>? kernelMacros = null,
        UscPlatform platform = UscPlatform.D3D11,
        UscPlatform buildPlatform = UscPlatform.D3D11,
        ulong compileFlags = 0,
        ulong requirements = 0,
        uint forceDxc = 0,
        uint forceFxc = 0,
        UscToolchain toolchain = UscToolchain.Default)
    {
        WriteCompileComputeKernelRequest(
            source,
            fileName,
            kernelName,
            platformKeywords,
            userKeywords,
            kernelMacros,
            platform,
            buildPlatform,
            compileFlags,
            requirements,
            forceDxc,
            forceFxc,
            toolchain);
        _wire.Flush();

        var result = new UscCompileComputeResult();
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

            if (head == "computeData:")
            {
                var parts = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                var ok = parts.Length > 1 && parts[1] == "1";
                var blob = _wire.ReadBuffer();

                result.Ok = ok;
                result.RawBlob = blob;
                if (ok)
                {
                    result.Dxbc = UscResponseParser.ExtractDxbc(blob);
                    result.ThreadGroupSize = UscResponseParser.ExtractComputeThreadGroupSize(blob);
                    result.Bindings = UscResponseParser.ExtractComputeBindings(blob);
                }

                return result;
            }

            throw new InvalidDataException($"Unexpected USC {ProtocolName} compileComputeKernel tag: '{line}'");
        }
    }

    public void Shutdown()
    {
        _wire.WriteString("c:shutdown");
        _wire.Flush();
    }

    private UscSnippet ParseSnippetHeader(string[] tokens, string body)
    {
        var snippetId = int.Parse(tokens[1], CultureInfo.InvariantCulture);
        var hardwareTierVariantsMask = tokens.Length > 3
            ? int.Parse(tokens[3], CultureInfo.InvariantCulture)
            : 0;
        var programMask = tokens.Length > 4
            ? int.Parse(tokens[4], CultureInfo.InvariantCulture)
            : 0;

        ulong compileFlags;
        UscSourceLanguage sourceLanguage;
        int startLine;

        if (_detected.Kind == UscProtocolKind.AsciiV1)
        {
            compileFlags = 0;
            sourceLanguage = tokens.Length > 5
                ? (UscSourceLanguage)int.Parse(tokens[5], CultureInfo.InvariantCulture)
                : UscSourceLanguage.Cg;
            startLine = tokens.Length > 10
                ? int.Parse(tokens[10], CultureInfo.InvariantCulture)
                : 0;
        }
        else
        {
            compileFlags = tokens.Length > 5
                ? ulong.Parse(tokens[5], CultureInfo.InvariantCulture)
                : 0UL;
            sourceLanguage = tokens.Length > 6
                ? (UscSourceLanguage)int.Parse(tokens[6], CultureInfo.InvariantCulture)
                : UscSourceLanguage.Cg;
            startLine = tokens.Length > 11
                ? int.Parse(tokens[11], CultureInfo.InvariantCulture)
                : 0;
        }

        return new UscSnippet(
            Id: snippetId,
            Text: body,
            ProgramMask: programMask,
            CompileFlags: compileFlags,
            SourceLanguage: sourceLanguage,
            StartLine: startLine,
            HardwareTierVariantsMask: hardwareTierVariantsMask);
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
        UscPlatform platform,
        ulong requirements,
        UscSourceLanguage sourceLanguage,
        ulong compileFlags,
        UscGraphicsTier graphicsTier,
        int startLine,
        UscToolchain toolchain)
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
            _wire.WriteUInt(unchecked((uint)compileFlags));
            _wire.WriteInt((int)sourceLanguage);
            _wire.WriteInt((int)stage);
            _wire.WriteInt((int)platform);
            _wire.WriteUInt(unchecked((uint)requirements));
            _wire.WriteInt((int)graphicsTier);
            _wire.WriteInt(startLine);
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
            _wire.WriteUInt64(compileFlags);
        else
            _wire.WriteUInt(unchecked((uint)compileFlags));
        _wire.WriteInt((int)sourceLanguage);
        _wire.WriteInt((int)stage);
        _wire.WriteInt((int)platform);
        if (_detected.Kind == UscProtocolKind.Binary64)
            _wire.WriteUInt64(requirements);
        else
            _wire.WriteUInt(unchecked((uint)requirements));
        _wire.WriteInt((int)graphicsTier);
        _wire.WriteInt(startLine);
        if (_detected.HasCompileInjectedCodeAndToolchain)
            _wire.WriteUInt((uint)toolchain);
    }

    private void WriteCompileComputeKernelRequest(
        string source,
        string fileName,
        string kernelName,
        IReadOnlyList<string> platformKeywords,
        IReadOnlyList<string> userKeywords,
        IReadOnlyDictionary<string, string>? kernelMacros,
        UscPlatform platform,
        UscPlatform buildPlatform,
        ulong compileFlags,
        ulong requirements,
        uint forceDxc,
        uint forceFxc,
        UscToolchain toolchain)
    {
        _wire.WriteString("c:compileComputeKernel");
        _wire.WriteString(source);
        _wire.WriteString(fileName);
        _wire.WriteString(kernelName);

        if (_detected.Kind == UscProtocolKind.AsciiV1)
        {
            WriteMacroPairs(kernelMacros);
            _wire.WriteInt((int)platform);
            _wire.WriteUInt(unchecked((uint)compileFlags));
            return;
        }

        if (_detected.HasCachingPreprocessor)
            _wire.WriteBool(false); // cachingPP
        _wire.WriteBool(false); // ppOnly
        _wire.WriteBool(false); // stripLineDirectives
        _wire.WriteUInt((uint)buildPlatform);
        WriteMacroPairs(kernelMacros);
        _wire.WriteStringList(platformKeywords);
        _wire.WriteStringList(userKeywords);
        _wire.WriteInt((int)platform);

        if (_detected.Kind == UscProtocolKind.Binary32)
        {
            _wire.WriteUInt(unchecked((uint)compileFlags));
            return;
        }

        if (_detected.Has64BitCompileFlags)
            _wire.WriteUInt64(compileFlags);
        else
            _wire.WriteUInt(unchecked((uint)compileFlags));

        var effectiveRequirements = requirements == 0 ? (ulong)UscShaderRequirements.Compute : requirements;
        _wire.WriteUInt64(effectiveRequirements);

        if (_detected.HasComputeForceDxcFxc)
        {
            _wire.WriteUInt(forceDxc);
            _wire.WriteUInt(forceFxc);
        }
        else if (_detected.HasCompileInjectedCodeAndToolchain)
        {
            _wire.WriteUInt((uint)toolchain);
        }
    }

    private void WriteMacroPairs(IReadOnlyDictionary<string, string>? macros)
    {
        if (macros is null || macros.Count == 0)
        {
            _wire.WriteInt(0);
            return;
        }

        _wire.WriteInt(macros.Count);
        foreach (var kv in macros)
        {
            _wire.WriteString(kv.Key);
            _wire.WriteString(kv.Value);
        }
    }

    private (ulong BaseRequirements, Dictionary<string, ulong> OverrideRequirements) ReadKeywordsEnd(bool is64)
    {
        _ = _wire.ReadString(); // alwaysIncludedUser / multi_compile keywords
        if (is64)
            _ = _wire.ReadString(); // dynamic_branch keywords
        _ = _wire.ReadString(); // builtin keywords

        ulong baseRequirements;
        var overrideRequirements = new Dictionary<string, ulong>(StringComparer.Ordinal);
        if (is64)
        {
            baseRequirements = _wire.ReadUInt64();
            var overrideCount = _wire.ReadUInt();
            for (uint i = 0; i < overrideCount; i++)
            {
                var keywordName = _wire.ReadString();
                var req = _wire.ReadUInt64();
                overrideRequirements[keywordName] = overrideRequirements.TryGetValue(keywordName, out var prev)
                    ? prev | req
                    : req;
            }
        }
        else
        {
            baseRequirements = _wire.ReadUInt();
            var overrideCount = _wire.ReadInt();
            for (var i = 0; i < overrideCount; i++)
            {
                var keywordName = _wire.ReadString();
                var req = _wire.ReadUInt();
                overrideRequirements[keywordName] = overrideRequirements.TryGetValue(keywordName, out var prev)
                    ? prev | req
                    : req;
            }
        }

        if (_detected.HasKeywordsPrunedAndUsed)
            _ = _wire.ReadString(); // usedKeywords

        return (baseRequirements, overrideRequirements);
    }

    private static UscPreprocessComputeResult FallbackPreprocessCompute(string source)
    {
        var uncommented = CommentsRegex().Replace(source, string.Empty);
        var kernels = new List<UscComputeKernelInfo>();
        foreach (Match match in PragmaKernelRegex().Matches(uncommented))
        {
            var body = match.Groups[1].Value.Trim();
            if (body.Length == 0)
                continue;

            var parts = body.Split([' ', '\t'], StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length == 0)
                continue;

            var kernelName = parts[0];
            var macros = new Dictionary<string, string>(StringComparer.Ordinal);
            for (var i = 1; i < parts.Length; i++)
            {
                var eqIdx = parts[i].IndexOf('=');
                if (eqIdx > 0)
                    macros[parts[i][..eqIdx]] = parts[i][(eqIdx + 1)..];
                else
                    macros[parts[i]] = "1";
            }

            kernels.Add(new UscComputeKernelInfo(kernelName, macros));
        }

        return new UscPreprocessComputeResult(
            Kernels: kernels,
            PreprocessedSource: source,
            BaseRequirements: (ulong)UscShaderRequirements.Compute,
            OverrideRequirements: new Dictionary<string, ulong>(StringComparer.Ordinal),
            GlobalKeywordGroups: [],
            LocalKeywordGroups: [],
            Errors: [],
            Ok: kernels.Count > 0,
            Supported: false);
    }

    [GeneratedRegex(@"//[^\r\n]*|/\*[\s\S]*?\*/")]
    private static partial Regex CommentsRegex();

    [GeneratedRegex(@"^\s*#\s*pragma\s+kernel\s+([^\r\n]+)", RegexOptions.Multiline)]
    private static partial Regex PragmaKernelRegex();
}
