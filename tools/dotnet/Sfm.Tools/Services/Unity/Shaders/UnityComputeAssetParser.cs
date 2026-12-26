using System.Buffers.Binary;
using System.Globalization;
using System.Text;
using Sfm.Tools.Services.Unity.Yaml;
using YamlDotNet.RepresentationModel;

namespace Sfm.Tools.Services.Unity.Shaders;

/// <summary>
/// Parses Unity <c>ComputeShader</c> (<c>!u!72</c>) <c>.asset</c> YAML exported by AssetRipper,
/// extracting D3D11 kernel variants, raw DXBC bytecode, <c>[numthreads]</c>, <c>cbVariantIndices</c>-resolved
/// constant buffer layouts, inline builtin samplers, and buffer/texture UAV/SRV bindings.
/// </summary>
internal static class UnityComputeAssetParser
{
    private const int GfxRendererD3D11 = 2;
    private const string DxbcHexMagic = "44584243";
    private const string CompNames = "xyzw";

    private static readonly YamlScalarNode KeyComputeShader = new("ComputeShader");
    private static readonly YamlScalarNode KeyName = new("m_Name");
    private static readonly YamlScalarNode KeyVariants = new("variants");
    private static readonly YamlScalarNode KeyTargetRenderer = new("targetRenderer");
    private static readonly YamlScalarNode KeyKernels = new("kernels");
    private static readonly YamlScalarNode KeyConstantBuffers = new("constantBuffers");
    private static readonly YamlScalarNode KeyKernelName = new("name");
    private static readonly YamlScalarNode KeyUniqueVariants = new("uniqueVariants");
    private static readonly YamlScalarNode KeyGlobalKeywords = new("globalKeywords");
    private static readonly YamlScalarNode KeyLocalKeywords = new("localKeywords");
    private static readonly YamlScalarNode KeyDynamicKeywords = new("dynamicKeywords");
    private static readonly YamlScalarNode KeyCbVariantIndices = new("cbVariantIndices");
    private static readonly YamlScalarNode KeyCbs = new("cbs");
    private static readonly YamlScalarNode KeyTextures = new("textures");
    private static readonly YamlScalarNode KeyBuiltinSamplers = new("builtinSamplers");
    private static readonly YamlScalarNode KeyInBuffers = new("inBuffers");
    private static readonly YamlScalarNode KeyOutBuffers = new("outBuffers");
    private static readonly YamlScalarNode KeyCode = new("code");
    private static readonly YamlScalarNode KeyThreadGroupSize = new("threadGroupSize");
    private static readonly YamlScalarNode KeyRequirements = new("requirements");
    private static readonly YamlScalarNode KeyKeywords = new("keywords");
    private static readonly YamlScalarNode KeyBindPoint = new("bindPoint");
    private static readonly YamlScalarNode KeySamplerBindPoint = new("samplerBindPoint");
    private static readonly YamlScalarNode KeyTexDimension = new("texDimension");
    private static readonly YamlScalarNode KeySampler = new("sampler");
    private static readonly YamlScalarNode KeyByteSize = new("byteSize");
    private static readonly YamlScalarNode KeyParams = new("params");
    private static readonly YamlScalarNode KeyType = new("type");
    private static readonly YamlScalarNode KeyOffset = new("offset");
    private static readonly YamlScalarNode KeyArraySize = new("arraySize");
    private static readonly YamlScalarNode KeyRowCount = new("rowCount");
    private static readonly YamlScalarNode KeyColCount = new("colCount");

    public static ComputeAssetParseResult ParseFile(string assetPath)
    {
        var yamlText = File.ReadAllText(assetPath, Encoding.UTF8);
        var fallbackName = Path.GetFileNameWithoutExtension(assetPath);
        return ParseYaml(yamlText, fallbackName);
    }

    public static ComputeAssetParseResult ParseYaml(string yamlText, string fallbackName = "")
    {
        var yamlFile = UnityYamlFile.Parse(yamlText);
        var doc = yamlFile.Documents.FirstOrDefault(d =>
                      d.ClassId == 72 ||
                      string.Equals(d.UnityType, "ComputeShader", StringComparison.Ordinal))
                  ?? yamlFile.Documents.FirstOrDefault()
                  ?? throw new InvalidDataException("ComputeShader YAML contains no documents.");

        return ParseRoot(doc.ParseRootUncached(), fallbackName);
    }

    public static ComputeAssetSummary? TrySummarizeBody(string? rawBody, string fallbackName)
    {
        if (string.IsNullOrWhiteSpace(rawBody))
            return null;

        try
        {
            var root = UnityYamlParser.ParseBody(rawBody);
            var csNode = GetComputeShaderMapping(root);
            if (csNode is null)
                return null;

            var name = GetScalar(csNode, KeyName);
            if (string.IsNullOrWhiteSpace(name))
                name = fallbackName;

            var selectedVariant = SelectD3D11Variant(csNode);
            if (selectedVariant is null)
                return new ComputeAssetSummary(name, [], 0);

            var kernelNames = new List<string>();
            var variantCount = 0;
            if (TryGetSequence(selectedVariant, KeyKernels, out var kernelsSeq))
            {
                foreach (var kNode in kernelsSeq.Children.OfType<YamlMappingNode>())
                {
                    var kName = GetScalar(kNode, KeyKernelName);
                    if (!string.IsNullOrWhiteSpace(kName))
                        kernelNames.Add(kName);
                    variantCount += GetKernelVariantNodes(kNode).Count;
                }
            }

            return new ComputeAssetSummary(name, kernelNames, variantCount);
        }
        catch
        {
            return null;
        }
    }

    public static ComputeAssetParseResult ParseRoot(YamlMappingNode root, string fallbackName = "")
    {
        var csNode = GetComputeShaderMapping(root)
                     ?? throw new InvalidDataException("Missing 'ComputeShader' root mapping in YAML document.");

        var name = GetScalar(csNode, KeyName);
        if (string.IsNullOrWhiteSpace(name))
            name = fallbackName;

        var selectedVariant = SelectD3D11Variant(csNode);
        if (selectedVariant is null)
        {
            var emptySha = UnityComputeHash.ComputeSourceSha256(name, []);
            return new ComputeAssetParseResult(name, [], [], emptySha, 0);
        }

        var cbPool = ParseConstantBufferPool(selectedVariant);
        var kernels = new List<ComputeKernelMeta>();
        var hashInput = new List<(ComputeKernelMeta Kernel, IReadOnlyList<byte[]> VariantBlobs)>();
        var dxbcVariants = new List<ExtractedComputeDxbcVariant>();
        var totalVariants = 0;
        var usedFileNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        if (TryGetSequence(selectedVariant, KeyKernels, out var kernelsSeq))
        {
            var kernelIndex = 0;
            foreach (var kNode in kernelsSeq.Children.OfType<YamlMappingNode>())
            {
                var kernelName = GetScalar(kNode, KeyKernelName) ?? $"Kernel_{kernelIndex}";
                var globalKws = ReadStringList(kNode, KeyGlobalKeywords);
                var localKws = ReadStringList(kNode, KeyLocalKeywords);
                var dynamicKws = ReadStringList(kNode, KeyDynamicKeywords);

                var variantMetas = new List<ComputeVariantMeta>();
                var variantBlobs = new List<byte[]>();

                var uvIndex = 0;
                foreach (var uvNode in GetKernelVariantNodes(kNode))
                {
                    var keywords = ReadStringList(uvNode, KeyKeywords);
                    keywords.Sort(StringComparer.Ordinal);

                    var baseTag = keywords.Count == 0
                        ? "base"
                        : "kw_" + string.Join("__", keywords.Select(SanitizeToken));
                    var safeKernel = SanitizeToken(kernelName);
                    var fileName = MakeUniqueDxbcFileName(kernelIndex, safeKernel, baseTag, uvIndex, usedFileNames);
                    var tag = ExtractTagFromFileName(fileName, kernelIndex, safeKernel, baseTag);

                    var threadGroupSize = DecodeThreadGroupSize(GetScalar(uvNode, KeyThreadGroupSize));
                    var requirements = GetUInt64(uvNode, KeyRequirements);
                    var codeHex = GetScalar(uvNode, KeyCode) ?? string.Empty;
                    var dxbc = DecodeHexBytes(codeHex);

                    var kernelParams = ParseKernelParams(uvNode, cbPool);

                    if (dxbc.Length > 0)
                        dxbcVariants.Add(new ExtractedComputeDxbcVariant(fileName, dxbc, kernelParams, threadGroupSize));

                    variantBlobs.Add(dxbc);
                    variantMetas.Add(new ComputeVariantMeta(
                        Tag: tag,
                        Keywords: keywords,
                        ThreadGroupSize: threadGroupSize,
                        Requirements: requirements,
                        DxbcFile: dxbc.Length > 0 ? fileName : "",
                        HlslFile: dxbc.Length > 0
                            ? UnityShaderFileNames.ReplaceDxbcSuffix(fileName, UnityShaderFileNames.AnnotatedHlslSuffix)
                            : "",
                        DxbcBytes: dxbc.Length,
                        Params: kernelParams));

                    totalVariants++;
                    uvIndex++;
                }

                var kernelMeta = new ComputeKernelMeta(
                    Index: kernelIndex,
                    Name: kernelName,
                    GlobalKeywords: globalKws,
                    LocalKeywords: localKws,
                    DynamicKeywords: dynamicKws,
                    Variants: variantMetas);
                kernels.Add(kernelMeta);
                hashInput.Add((kernelMeta, variantBlobs));
                kernelIndex++;
            }
        }

        var sha256 = UnityComputeHash.ComputeSourceSha256(name, hashInput);
        return new ComputeAssetParseResult(name, kernels, dxbcVariants, sha256, totalVariants);
    }

    public static string DecodeBuiltinSamplerName(int samplerBits)
    {
        var filter = (samplerBits & 0x3) switch
        {
            0 => "Point",
            1 => "Linear",
            2 => "Trilinear",
            _ => "Point",
        };

        static string WrapName(int bits) => (bits & 0x3) switch
        {
            0 => "Repeat",
            1 => "Clamp",
            2 => "Mirror",
            3 => "MirrorOnce",
            _ => "Repeat",
        };

        var wrapU = WrapName(samplerBits >> 2);
        var wrapV = WrapName(samplerBits >> 4);
        var wrapW = WrapName(samplerBits >> 6);

        return wrapU == wrapV && wrapV == wrapW
            ? $"sampler_{filter}{wrapU}"
            : $"sampler_{filter}{wrapU}U{wrapV}V{wrapW}W";
    }

    public static string DescribeTexDimension(int texDimension, bool isUav) =>
        isUav
            ? texDimension switch
            {
                -1 => "RWStructuredBuffer",
                1 => "RWTexture1D",
                2 => "RWTexture2D",
                3 => "RWTexture3D",
                5 => "RWTexture2DArray",
                _ => $"RWResource(dim={texDimension})",
            }
            : texDimension switch
            {
                -1 => "StructuredBuffer",
                1 => "Texture1D",
                2 => "Texture2D",
                3 => "Texture3D",
                4 => "TextureCube",
                5 => "Texture2DArray",
                6 => "TextureCubeArray",
                _ => $"Texture(dim={texDimension})",
            };

    public static uint[] DecodeThreadGroupSize(string? hex)
    {
        var bytes = DecodeHexBytes(hex);
        if (bytes.Length < 12)
            return [1u, 1u, 1u];

        var x = BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(0, 4));
        var y = BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(4, 4));
        var z = BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(8, 4));
        return [Math.Max(1u, x), Math.Max(1u, y), Math.Max(1u, z)];
    }

    public static uint[] DecodeUInt32HexArray(string? hex)
    {
        var bytes = DecodeHexBytes(hex);
        if (bytes.Length < 4)
            return [];

        var count = bytes.Length / 4;
        var result = new uint[count];
        for (var i = 0; i < count; i++)
            result[i] = BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(i * 4, 4));
        return result;
    }

    public static string MakeSlug(string computeName, bool disambiguate = false, string? guid = null, string? sourceSha256 = null)
    {
        var baseSlug = computeName
            .Replace("/", "__", StringComparison.Ordinal)
            .Replace(" ", "_", StringComparison.Ordinal);
        if (!disambiguate)
            return baseSlug;

        var suffix = !string.IsNullOrWhiteSpace(guid) && guid.Length >= 8
            ? guid[..8].ToLowerInvariant()
            : !string.IsNullOrWhiteSpace(sourceSha256) && sourceSha256.Length >= 8
                ? sourceSha256[..8].ToLowerInvariant()
                : "dup";
        return $"{baseSlug}__{suffix}";
    }

    private static YamlMappingNode? GetComputeShaderMapping(YamlMappingNode root)
    {
        if (root.Children.TryGetValue(KeyComputeShader, out var csNode) && csNode is YamlMappingNode csMap)
            return csMap;

        foreach (var (_, value) in root.Children)
        {
            if (value is YamlMappingNode map)
                return map;
        }

        return null;
    }

    private static YamlMappingNode? SelectD3D11Variant(YamlMappingNode csNode)
    {
        if (!TryGetSequence(csNode, KeyVariants, out var variantsSeq))
            return null;

        YamlMappingNode? dxbcFallback = null;
        foreach (var variantNode in variantsSeq.Children.OfType<YamlMappingNode>())
        {
            if (GetInt(variantNode, KeyTargetRenderer) == GfxRendererD3D11)
                return variantNode;

            if (dxbcFallback is null && VariantContainsDxbc(variantNode))
                dxbcFallback = variantNode;
        }

        return dxbcFallback;
    }

    private static List<YamlMappingNode> GetKernelVariantNodes(YamlMappingNode kNode)
    {
        if (TryGetSequence(kNode, KeyUniqueVariants, out var uvSeq))
            return uvSeq.Children.OfType<YamlMappingNode>().ToList();
        return GetScalar(kNode, KeyCode) is not null ? [kNode] : [];
    }

    private static bool VariantContainsDxbc(YamlMappingNode variantNode)
    {
        if (!TryGetSequence(variantNode, KeyKernels, out var kernelsSeq))
            return false;

        foreach (var kNode in kernelsSeq.Children.OfType<YamlMappingNode>())
        {
            foreach (var uvNode in GetKernelVariantNodes(kNode))
            {
                var code = GetScalar(uvNode, KeyCode);
                if (code is not null && code.StartsWith(DxbcHexMagic, StringComparison.OrdinalIgnoreCase))
                    return true;
            }
        }

        return false;
    }

    private static List<ShaderConstantBuffer> ParseConstantBufferPool(YamlMappingNode variantNode)
    {
        var pool = new List<ShaderConstantBuffer>();
        if (!TryGetSequence(variantNode, KeyConstantBuffers, out var cbSeq))
            return pool;

        foreach (var cbNode in cbSeq.Children.OfType<YamlMappingNode>())
        {
            var cbName = GetScalar(cbNode, KeyKernelName) ?? "";
            var byteSize = GetInt(cbNode, KeyByteSize);
            var fields = new List<ShaderBufferField>();
            var matrices = new List<ShaderMatrixField>();

            if (TryGetSequence(cbNode, KeyParams, out var paramsSeq))
            {
                foreach (var pNode in paramsSeq.Children.OfType<YamlMappingNode>())
                {
                    var pName = GetScalar(pNode, KeyKernelName) ?? "";
                    var type = GetInt(pNode, KeyType);
                    var offset = GetInt(pNode, KeyOffset);
                    var arraySize = GetInt(pNode, KeyArraySize);
                    var rows = Math.Max(1, GetInt(pNode, KeyRowCount, 1));
                    var cols = Math.Max(1, GetInt(pNode, KeyColCount, 1));
                    var reg = $"[{offset / 16}]";
                    var compOffset = (offset % 16) / 4;

                    if (rows > 1 && cols > 1)
                    {
                        matrices.Add(new ShaderMatrixField(pName, offset, reg, rows, cols, arraySize, type));
                    }
                    else
                    {
                        var swizLen = Math.Min(cols, Math.Max(0, CompNames.Length - compOffset));
                        var regLabel = cols == 4 && compOffset == 0
                            ? reg
                            : $"{reg}.{CompNames.Substring(compOffset, swizLen)}";
                        fields.Add(new ShaderBufferField(pName, offset, regLabel, compOffset, rows, cols, arraySize, type));
                    }
                }
            }

            pool.Add(new ShaderConstantBuffer(cbName, byteSize, fields, matrices));
        }

        return pool;
    }

    private static ComputeKernelParams ParseKernelParams(
        YamlMappingNode uvNode,
        IReadOnlyList<ShaderConstantBuffer> cbPool)
    {
        var result = new ComputeKernelParams();
        var cbVariantIndices = DecodeUInt32HexArray(GetScalar(uvNode, KeyCbVariantIndices));

        if (TryGetSequence(uvNode, KeyCbs, out var cbsSeq))
        {
            var idx = 0;
            foreach (var cbBindNode in cbsSeq.Children.OfType<YamlMappingNode>())
            {
                var cbName = GetScalar(cbBindNode, KeyKernelName) ?? "";
                var bindPoint = GetInt(cbBindNode, KeyBindPoint);
                result.CbBindings.Add(new ShaderCbBinding(cbName, bindPoint));

                var resolvedCb = idx < cbVariantIndices.Length && cbVariantIndices[idx] < cbPool.Count
                    ? cbPool[(int)cbVariantIndices[idx]]
                    : cbPool.FirstOrDefault(c => string.Equals(c.Name, cbName, StringComparison.Ordinal));

                if (resolvedCb is not null &&
                    !result.ConstantBuffers.Any(existing =>
                        string.Equals(existing.Name, resolvedCb.Name, StringComparison.Ordinal) &&
                        existing.Size == resolvedCb.Size &&
                        existing.Fields.Count == resolvedCb.Fields.Count))
                {
                    result.ConstantBuffers.Add(resolvedCb);
                }

                idx++;
            }
        }

        ReadResourceBindings(uvNode, KeyTextures, result.Textures);
        ReadResourceBindings(uvNode, KeyInBuffers, result.InBuffers);
        ReadResourceBindings(uvNode, KeyOutBuffers, result.OutBuffers);

        if (TryGetSequence(uvNode, KeyBuiltinSamplers, out var samplersSeq))
        {
            foreach (var sNode in samplersSeq.Children.OfType<YamlMappingNode>())
            {
                var samplerBits = GetInt(sNode, KeySampler);
                var bindPoint = GetInt(sNode, KeyBindPoint);
                result.BuiltinSamplers.Add(new ComputeBuiltinSampler(
                    samplerBits,
                    bindPoint,
                    DecodeBuiltinSamplerName(samplerBits)));
            }
        }

        return result;
    }

    private static void ReadResourceBindings(
        YamlMappingNode parent,
        YamlScalarNode key,
        List<ComputeResourceBinding> target)
    {
        if (!TryGetSequence(parent, key, out var seq))
            return;

        foreach (var node in seq.Children.OfType<YamlMappingNode>())
        {
            var name = GetScalar(node, KeyKernelName) ?? "";
            var bindPoint = GetInt(node, KeyBindPoint);
            var hasExplicitSampler = node.Children.ContainsKey(KeySamplerBindPoint);
            var samplerBindPoint = GetInt(node, KeySamplerBindPoint, -1);
            if (!hasExplicitSampler && Equals(key, KeyTextures))
            {
                samplerBindPoint = (short)((bindPoint >> 16) & 0xFFFF);
                bindPoint = unchecked((short)bindPoint);
            }

            var texDim = GetInt(node, KeyTexDimension, -1);
            target.Add(new ComputeResourceBinding(name, bindPoint, samplerBindPoint, texDim));
        }
    }

    private static byte[] DecodeHexBytes(string? hex)
    {
        if (string.IsNullOrWhiteSpace(hex))
            return [];

        var trimmed = hex.Trim();
        if (trimmed.Length % 2 != 0)
            return [];

        try
        {
            return Convert.FromHexString(trimmed);
        }
        catch (FormatException)
        {
            return [];
        }
    }

    private static string MakeUniqueDxbcFileName(
        int kernelIndex,
        string safeKernel,
        string baseTag,
        int variantIndex,
        HashSet<string> usedFileNames)
    {
        var candidate = $"k{kernelIndex}_{safeKernel}_{baseTag}{UnityShaderFileNames.DxbcSuffix}";
        if (usedFileNames.Add(candidate))
            return candidate;

        var disambiguated = $"k{kernelIndex}_{safeKernel}_{baseTag}_v{variantIndex}{UnityShaderFileNames.DxbcSuffix}";
        usedFileNames.Add(disambiguated);
        return disambiguated;
    }

    private static string ExtractTagFromFileName(string fileName, int kernelIndex, string safeKernel, string fallbackTag)
    {
        var prefix = $"k{kernelIndex}_{safeKernel}_";
        if (fileName.StartsWith(prefix, StringComparison.Ordinal) &&
            fileName.EndsWith(UnityShaderFileNames.DxbcSuffix, StringComparison.OrdinalIgnoreCase))
        {
            return fileName[prefix.Length..^UnityShaderFileNames.DxbcSuffix.Length];
        }

        return fallbackTag;
    }

    private static string SanitizeToken(string raw)
    {
        var sb = new StringBuilder(raw.Length);
        foreach (var ch in raw)
        {
            sb.Append(char.IsLetterOrDigit(ch) || ch is '_' or '-' or '.' ? ch : '_');
        }

        return sb.Length > 0 ? sb.ToString() : "unnamed";
    }

    private static bool TryGetSequence(YamlMappingNode map, YamlScalarNode key, out YamlSequenceNode seq)
    {
        if (map.Children.TryGetValue(key, out var node) && node is YamlSequenceNode s)
        {
            seq = s;
            return true;
        }

        seq = null!;
        return false;
    }

    private static List<string> ReadStringList(YamlMappingNode map, YamlScalarNode key)
    {
        var list = new List<string>();
        if (!TryGetSequence(map, key, out var seq))
            return list;

        foreach (var child in seq.Children)
        {
            if (child is YamlScalarNode scalar && !string.IsNullOrWhiteSpace(scalar.Value))
                list.Add(scalar.Value);
        }

        return list;
    }

    private static string? GetScalar(YamlMappingNode map, YamlScalarNode key) =>
        map.Children.TryGetValue(key, out var node) && node is YamlScalarNode scalar
            ? scalar.Value
            : null;

    private static int GetInt(YamlMappingNode map, YamlScalarNode key, int defaultValue = 0)
    {
        var raw = GetScalar(map, key);
        return raw is not null && int.TryParse(raw.Trim(), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var val)
            ? val
            : defaultValue;
    }

    private static ulong GetUInt64(YamlMappingNode map, YamlScalarNode key, ulong defaultValue = 0)
    {
        var raw = GetScalar(map, key);
        return raw is not null && ulong.TryParse(raw.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var val)
            ? val
            : defaultValue;
    }
}
