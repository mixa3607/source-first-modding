using System.Text.Json;

namespace Sfm.Tools.Services.Unity.Shaders;

/// <summary>
/// Parses a single AssetRipper Unity Shader JSON dump (properties, passes, LZ4 subprograms,
/// variant selection, and DXBC payloads).
/// </summary>
internal sealed class UnityShaderDumpParser
{
    public ShaderDumpParseResult Parse(JsonElement shaderRoot, string name, string fallback)
    {
        var decompressed = UnityShaderBlobParser.DecompressPlatformBlobSegments(shaderRoot);
        var parsedForm = shaderRoot.GetProperty("m_ParsedForm");
        var subShaders = parsedForm.TryGetProperty("m_SubShaders", out var ss) && ss.ValueKind == JsonValueKind.Array
            ? ss
            : default;
        var props = ExtractProperties(parsedForm);
        var passesMeta = new List<ShaderPassMeta>();
        var dxbcVariants = new List<ExtractedDxbcVariant>();
        var variantsCount = 0;
        var parseErrors = 0;
        var vsWithCbs = 0;

        var passIndex = 0;
        if (subShaders.ValueKind == JsonValueKind.Array && subShaders.GetArrayLength() > 0)
        {
            foreach (var passEl in subShaders[0].GetProperty("m_Passes").EnumerateArray())
            {
                var state = passEl.GetProperty("m_State");
                var nameIndices = ReadNameIndices(passEl);
                var invNameIndices = nameIndices.ToDictionary(kv => kv.Value, kv => kv.Key);
                var keywordLookup = UnityShaderVariantSelector.ReadKeywordLookup(parsedForm, invNameIndices);
                var vsProg = passEl.GetProperty("m_ProgVertex");
                var psProg = passEl.GetProperty("m_ProgFragment");
                var vsSubProgs = UnityShaderVariantSelector.ResolveKeywords(
                    UnityShaderBlobParser.GetSubPrograms(vsProg), keywordLookup);
                var psSubProgs = UnityShaderVariantSelector.ResolveKeywords(
                    UnityShaderBlobParser.GetSubPrograms(psProg), keywordLookup);

                var stageEntries = new List<(string Stage, JsonElement Prog, List<ResolvedShaderSubProgram> SubProgs)>
                {
                    ("vs", vsProg, vsSubProgs),
                    ("ps", psProg, psSubProgs),
                };

                foreach (var (optStage, optPropName) in new[]
                         {
                             ("hs", "m_ProgHull"),
                             ("ds", "m_ProgDomain"),
                             ("gs", "m_ProgGeometry"),
                         })
                {
                    if (passEl.TryGetProperty(optPropName, out var optProg) && optProg.ValueKind == JsonValueKind.Object)
                    {
                        var optSubProgs = UnityShaderVariantSelector.ResolveKeywords(
                            UnityShaderBlobParser.GetSubPrograms(optProg), keywordLookup);
                        if (optSubProgs.Count > 0)
                            stageEntries.Add((optStage, optProg, optSubProgs));
                    }
                }

                var coOccurring = UnityShaderVariantSelector.AnalyzeCoOccurringKeywords(
                    stageEntries.Select(e => (IReadOnlyList<ResolvedShaderSubProgram>)e.SubProgs).ToList());
                var variants = new List<ShaderVariantMeta>();
                var vpCount = vsSubProgs.Count;
                var fpCount = psSubProgs.Count;

                foreach (var (stage, prog, subProgs) in stageEntries)
                {
                    JsonElement? commonParams = prog.TryGetProperty("m_CommonParameters", out var cp) ? cp : null;
                    var picked = UnityShaderVariantSelector.PickVariants(subProgs, passIndex);

                    foreach (var (tag, sp) in picked)
                    {
                        var blobIndex = sp.Element.GetProperty("m_BlobIndex").GetInt32();
                        ShaderSubProgramEntry entry;
                        try
                        {
                            var paramBlob = sp.ParameterBlobIndex is { } pIdx
                                ? UnityShaderBlobParser.ReadBlobEntry(decompressed, pIdx)
                                : ReadOnlySpan<byte>.Empty;
                            entry = UnityShaderBlobParser.ParseSubProgramEntry(
                                UnityShaderBlobParser.ReadBlobEntry(decompressed, blobIndex),
                                paramBlob,
                                commonParams,
                                invNameIndices);
                        }
                        catch (Exception ex) when (ex is InvalidDataException or ArgumentOutOfRangeException or OverflowException or IndexOutOfRangeException)
                        {
                            entry = new ShaderSubProgramEntry(
                                [], [], [],
                                new ShaderSubProgramParams { ParseError = $"{ex.GetType().Name}: {ex.Message}" });
                        }

                        if (entry.Params.ParseError is not null)
                            parseErrors++;
                        if (stage == "vs" && entry.Params.ConstantBuffers.Count > 0)
                            vsWithCbs++;

                        var fname = $"p{passIndex}_{stage}_{tag}{UnityShaderFileNames.DxbcSuffix}";
                        if (entry.Dxbc.Length > 0)
                            dxbcVariants.Add(new ExtractedDxbcVariant(fname, entry.Dxbc, entry.Params));

                        variantsCount++;

                        var customKeywords = entry.GlobalKeywords
                            .Concat(entry.LocalKeywords)
                            .Where(k => !UnityShaderVariantSelector.IsStandardKeyword(k))
                            .Distinct(StringComparer.Ordinal)
                            .OrderBy(k => k, StringComparer.Ordinal)
                            .ToList();

                        variants.Add(new ShaderVariantMeta(
                            Stage: stage,
                            Tag: tag,
                            BlobIndex: blobIndex,
                            GlobalKeywords: entry.GlobalKeywords,
                            LocalKeywords: entry.LocalKeywords,
                            CustomKeywords: customKeywords,
                            DxbcFile: entry.Dxbc.Length > 0 ? fname : "",
                            HlslFile: entry.Dxbc.Length > 0
                                ? UnityShaderFileNames.ReplaceDxbcSuffix(fname, UnityShaderFileNames.AnnotatedHlslSuffix)
                                : "",
                            DxbcBytes: entry.Dxbc.Length,
                            Params: entry.Params));
                    }
                }

                passesMeta.Add(new ShaderPassMeta(
                    Index: passIndex,
                    Name: TryGetString(state, "m_Name") ?? TryGetString(passEl, "m_Name") ?? "",
                    Type: TryGetInt(passEl, "m_Type"),
                    Tags: TryCloneNested(state, "m_Tags", "m_Tags"),
                    Cull: TryCloneProperty(state, "m_Culling"),
                    ZWrite: TryCloneProperty(state, "m_ZWrite"),
                    ZTest: TryCloneProperty(state, "m_ZTest"),
                    RtBlend0: TryCloneProperty(state, "m_RtBlend0"),
                    AlphaToMask: TryCloneProperty(state, "m_AlphaToMask"),
                    Keywords: keywordLookup.Values.Distinct(StringComparer.Ordinal).OrderBy(k => k, StringComparer.Ordinal).ToList(),
                    CoOccurringKeywords: coOccurring,
                    VpCount: vpCount,
                    FpCount: fpCount,
                    Variants: variants,
                    UseName: TryGetString(passEl, "m_UseName"),
                    TextureName: TryGetString(passEl, "m_TextureName"),
                    OffsetFactor: TryCloneProperty(state, "m_OffsetFactor"),
                    OffsetUnits: TryCloneProperty(state, "m_OffsetUnits"),
                    StencilRef: TryCloneProperty(state, "m_StencilRef"),
                    StencilReadMask: TryCloneProperty(state, "m_StencilReadMask"),
                    StencilWriteMask: TryCloneProperty(state, "m_StencilWriteMask"),
                    StencilOp: TryCloneProperty(state, "m_StencilOp")));

                passIndex++;
            }
        }

        int? subShaderLod = null;
        JsonElement? subShaderTags = null;
        if (subShaders.ValueKind == JsonValueKind.Array && subShaders.GetArrayLength() > 0)
        {
            subShaderLod = TryGetInt(subShaders[0], "m_LOD");
            subShaderTags = TryCloneNested(subShaders[0], "m_Tags", "m_Tags");
        }

        var meta = new ShaderExtractMeta(
            Name: name,
            Fallback: fallback,
            DefaultTextures: TryCloneProperty(shaderRoot, "m_DefaultTextures"),
            NonModifiableTextures: TryCloneProperty(shaderRoot, "m_NonModifiableTextures"),
            Props: props,
            Passes: passesMeta,
            CustomEditor: TryGetString(parsedForm, "m_CustomEditorName"),
            SubShaderLod: subShaderLod,
            SubShaderTags: subShaderTags);

        return new ShaderDumpParseResult(meta, dxbcVariants, variantsCount, parseErrors, vsWithCbs);
    }

    public string MakeSlug(
        string shaderName,
        bool disambiguate = false,
        string? guid = null,
        string? sourceSha256 = null)
    {
        var baseSlug = shaderName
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

    private static List<ShaderPropertyMeta> ExtractProperties(JsonElement parsedForm)
    {
        var list = new List<ShaderPropertyMeta>();
        if (!parsedForm.TryGetProperty("m_PropInfo", out var propInfo) ||
            !propInfo.TryGetProperty("m_Props", out var propsEl))
        {
            return list;
        }

        foreach (var pr in propsEl.EnumerateArray())
        {
            List<string>? attributes = null;
            if (pr.TryGetProperty("m_Attributes", out var attrsEl) && attrsEl.ValueKind == JsonValueKind.Array)
            {
                attributes = [];
                foreach (var a in attrsEl.EnumerateArray())
                {
                    if (a.ValueKind == JsonValueKind.String && a.GetString() is { Length: > 0 } attrStr)
                        attributes.Add(attrStr);
                }
            }

            list.Add(new ShaderPropertyMeta(
                Name: TryGetString(pr, "m_Name") ?? "",
                Desc: TryGetString(pr, "m_Description") ?? "",
                Type: pr.GetProperty("m_Type").GetInt32(),
                Flags: pr.GetProperty("m_Flags").GetUInt32(),
                Def:
                [
                    pr.GetProperty("m_DefValue_0_").GetDouble(),
                    pr.GetProperty("m_DefValue_1_").GetDouble(),
                    pr.GetProperty("m_DefValue_2_").GetDouble(),
                    pr.GetProperty("m_DefValue_3_").GetDouble(),
                ],
                DefTex: TryCloneProperty(pr, "m_DefTexture"),
                Attributes: attributes));
        }

        return list;
    }

    private static Dictionary<string, int> ReadNameIndices(JsonElement passEl)
    {
        var map = new Dictionary<string, int>(StringComparer.Ordinal);
        if (!passEl.TryGetProperty("m_NameIndices", out var ni) || ni.ValueKind != JsonValueKind.Object)
            return map;

        foreach (var prop in ni.EnumerateObject())
            map[prop.Name] = prop.Value.GetInt32();
        return map;
    }

    private static string? TryGetString(JsonElement el, string prop) =>
        el.TryGetProperty(prop, out var val) && val.ValueKind == JsonValueKind.String ? val.GetString() : null;

    private static int? TryGetInt(JsonElement el, string prop) =>
        el.TryGetProperty(prop, out var val) && val.ValueKind == JsonValueKind.Number ? val.GetInt32() : null;

    private static JsonElement? TryCloneProperty(JsonElement el, string prop) =>
        el.TryGetProperty(prop, out var val) ? val.Clone() : null;

    private static JsonElement? TryCloneNested(JsonElement el, string prop1, string prop2) =>
        el.TryGetProperty(prop1, out var mid) && mid.TryGetProperty(prop2, out var val) ? val.Clone() : null;
}
