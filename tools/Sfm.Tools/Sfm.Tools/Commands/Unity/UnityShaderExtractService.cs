using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;
using Sfm.Tools.Services;

namespace Sfm.Tools.Commands.Unity;

internal sealed class UnityShaderExtractService(
    IRepoManager repoManager,
    ILogger<UnityShaderExtractService> logger)
{
    private static readonly JsonSerializerOptions MetaJsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
    };

    private readonly IRepoManager _repoManager = repoManager;
    private readonly ILogger<UnityShaderExtractService> _logger = logger;

    public async Task<UnityShaderExtractResult> ExtractAsync(
        UnityShaderExtractOptions options,
        CancellationToken cancellationToken)
    {
        var dbPath = Path.GetFullPath(options.UnityDbPath);
        if (!File.Exists(dbPath))
            throw new FileNotFoundException($"Unity assets SQLite DB not found: '{dbPath}'.", dbPath);

        var primaryRoot = Path.GetFullPath(options.PrimaryRoot);
        if (!Directory.Exists(primaryRoot))
            throw new DirectoryNotFoundException($"Primary root directory not found: '{primaryRoot}'.");

        var outDir = Path.GetFullPath(options.OutDir);
        Directory.CreateDirectory(outDir);

        var decompilerPath = ResolveDecompilerPath(options.DecompilerPath);
        var shaderRows = QueryShaders(dbPath, options.NamePrefixes);

        var dxbcTasks = new List<(string DxbcPath, ShaderSubProgramParams Params)>();
        var summaries = new List<UnityShaderExtractSummary>();
        var parseErrors = 0;
        var vsWithCbs = 0;

        foreach (var (name, jsonPath, fallback) in shaderRows)
        {
            var fullJsonPath = Path.Combine(primaryRoot, jsonPath.Replace('/', Path.DirectorySeparatorChar));
            if (!File.Exists(fullJsonPath))
                throw new FileNotFoundException($"Shader JSON dump not found: '{fullJsonPath}'.", fullJsonPath);

            using var doc = JsonDocument.Parse(
                await File.ReadAllTextAsync(fullJsonPath, Encoding.UTF8, cancellationToken));
            var root = doc.RootElement;

            var slug = MakeSlug(name);
            var shaderDir = Path.Combine(outDir, slug);
            Directory.CreateDirectory(shaderDir);

            var decompressed = UnityShaderBlobParser.DecompressPlatformBlobSegments(root);
            var parsedForm = root.GetProperty("m_ParsedForm");
            var subShaders = parsedForm.TryGetProperty("m_SubShaders", out var ss) && ss.ValueKind == JsonValueKind.Array
                ? ss
                : default;
            var props = ExtractProperties(parsedForm);
            var passesMeta = new List<ShaderPassMeta>();
            var variantsCount = 0;

            var passIndex = 0;
            if (subShaders.ValueKind == JsonValueKind.Array && subShaders.GetArrayLength() > 0)
            {
                foreach (var passEl in subShaders[0].GetProperty("m_Passes").EnumerateArray())
                {
                    var state = passEl.GetProperty("m_State");
                    var nameIndices = ReadNameIndices(passEl);
                    var invNameIndices = nameIndices.ToDictionary(kv => kv.Value, kv => kv.Key);
                    var keywordLookup = UnityShaderVariantSelector.ReadKeywordLookup(parsedForm, invNameIndices);
                    var coOccurring = UnityShaderVariantSelector.AnalyzeCoOccurringKeywords(passEl, keywordLookup);
                    var variants = new List<ShaderVariantMeta>();
                    var vpCount = 0;
                    var fpCount = 0;

                    foreach (var (stage, progKey) in new[] { ("vs", "m_ProgVertex"), ("ps", "m_ProgFragment") })
                    {
                        var prog = passEl.GetProperty(progKey);
                        var subProgs = UnityShaderBlobParser.GetSubPrograms(prog);
                        if (stage == "vs") vpCount = subProgs.Count;
                        else fpCount = subProgs.Count;

                        JsonElement? commonParams = prog.TryGetProperty("m_CommonParameters", out var cp) ? cp : null;
                        var picked = UnityShaderVariantSelector.PickVariants(subProgs, keywordLookup, passIndex);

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
                        catch (Exception ex) when (ex is InvalidDataException or ArgumentOutOfRangeException)
                        {
                            entry = new ShaderSubProgramEntry(
                                0, 0, [], [], [],
                                new ShaderSubProgramParams { ParseError = $"{ex.GetType().Name}: {ex.Message}" });
                        }

                        if (entry.Params.ParseError is not null)
                            parseErrors++;
                        if (stage == "vs" && entry.Params.ConstantBuffers.Count > 0)
                            vsWithCbs++;

                        var fname = $"p{passIndex}_{stage}_{tag}.dxbc";
                        if (entry.Dxbc.Length > 0)
                        {
                            var dxbcPath = Path.Combine(shaderDir, fname);
                            await File.WriteAllBytesAsync(dxbcPath, entry.Dxbc, cancellationToken);
                            dxbcTasks.Add((dxbcPath, entry.Params));
                        }

                        variantsCount++;

                        variants.Add(new ShaderVariantMeta(
                            Stage: stage,
                            Tag: tag,
                            BlobIndex: blobIndex,
                            GlobalKeywords: entry.GlobalKeywords,
                            LocalKeywords: entry.LocalKeywords,
                            DxbcFile: entry.Dxbc.Length > 0 ? fname : "",
                            HlslFile: entry.Dxbc.Length > 0
                                ? fname.Replace(".dxbc", ".annotated.hlsl", StringComparison.Ordinal)
                                : "",
                            DxbcBytes: entry.Dxbc.Length,
                            Params: entry.Params));
                    }
                }

                passesMeta.Add(new ShaderPassMeta(
                    Index: passIndex,
                    Name: TryGetString(state, "m_Name") ?? "",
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
                    Variants: variants));

                    passIndex++;
                }
            }

            var meta = new ShaderExtractMeta(
                Name: name,
                Fallback: fallback,
                DefaultTextures: TryCloneProperty(root, "m_DefaultTextures"),
                NonModifiableTextures: TryCloneProperty(root, "m_NonModifiableTextures"),
                Props: props,
                Passes: passesMeta);

            var metaJson = JsonSerializer.Serialize(meta, MetaJsonOptions);
            await File.WriteAllTextAsync(Path.Combine(shaderDir, "meta.json"), metaJson, UnityYamlFileTools.Utf8NoBom,
                cancellationToken);

            var p0Ps = passesMeta.Count > 0
                ? passesMeta[0].Variants.Where(v => v.Stage == "ps").Select(v => v.Tag).ToList()
                : [];
            summaries.Add(new UnityShaderExtractSummary(name, slug, props.Count, passesMeta.Count, variantsCount, p0Ps));
        }

        var decompiledOk = 0;
        var decompiledFail = 0;
        var annotatedCount = 0;

        if (decompilerPath is not null && dxbcTasks.Count > 0)
        {
            (decompiledOk, decompiledFail) = await UnityShaderDecompilerRunner.DecompileBatchAsync(
                decompilerPath,
                dxbcTasks.Select(t => t.DxbcPath).ToList(),
                cancellationToken);

            foreach (var (dxbcPath, parameters) in dxbcTasks)
            {
                var hlslPath = UnityShaderDecompilerRunner.ReplaceDxbcSuffix(dxbcPath, ".3dmigoto.hlsl");
                if (!File.Exists(hlslPath))
                    continue;

                var hlsl = await File.ReadAllTextAsync(hlslPath, Encoding.UTF8, cancellationToken);
                var annotated = UnityShaderHlslAnnotator.AnnotateHlsl(hlsl, parameters);
                var annotatedPath = UnityShaderDecompilerRunner.ReplaceDxbcSuffix(dxbcPath, ".annotated.hlsl");
                await File.WriteAllTextAsync(annotatedPath, annotated, UnityYamlFileTools.Utf8NoBom, cancellationToken);
                annotatedCount++;
            }
        }

        _logger.LogInformation(
            "Extracted {Shaders} shaders ({Dxbc} DXBC, parseErrors={ParseErrors}, vsWithCBs={VsCbs}, decompiled={Ok}/{Total}, annotated={Annotated})",
            summaries.Count, dxbcTasks.Count, parseErrors, vsWithCbs, decompiledOk, dxbcTasks.Count, annotatedCount);

        return new UnityShaderExtractResult(
            OutDir: outDir,
            ShadersExtracted: summaries.Count,
            DxbcExtracted: dxbcTasks.Count,
            ParseErrors: parseErrors,
            VsWithConstantBuffers: vsWithCbs,
            DecompiledOk: decompiledOk,
            DecompiledFailed: decompiledFail,
            AnnotatedCount: annotatedCount,
            DecompilerUsed: decompilerPath,
            Shaders: summaries);
    }

    private string? ResolveDecompilerPath(string? explicitPath)
    {
        if (!string.IsNullOrWhiteSpace(explicitPath))
        {
            var full = Path.GetFullPath(explicitPath);
            if (!File.Exists(full))
                throw new FileNotFoundException($"Decompiler executable not found: '{full}'.", full);
            return full;
        }

        try
        {
            var repoRoot = _repoManager.GetRepoRoot(Directory.GetCurrentDirectory());
            var candidate = Path.Combine(repoRoot, "vendor", "3dmigoto", "install", "cmd_Decompiler.exe");
            return File.Exists(candidate) ? candidate : null;
        }
        catch
        {
            return null;
        }
    }

    private static List<(string Name, string JsonPath, string Fallback)> QueryShaders(
        string dbPath,
        IReadOnlyList<string> namePrefixes)
    {
        using var con = new SqliteConnection($"Data Source={dbPath};Mode=ReadOnly");
        con.Open();

        using var cmd = con.CreateCommand();
        cmd.CommandText = "SELECT name, json_path, fallback_name FROM shaders GROUP BY name ORDER BY name";

        var rows = new List<(string Name, string JsonPath, string Fallback)>();
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            var name = reader.GetString(0);
            var jsonPath = reader.GetString(1);
            var fallback = reader.IsDBNull(2) ? "" : reader.GetString(2);

            if (namePrefixes.Count > 0)
            {
                if (!namePrefixes.Any(prefix => name.StartsWith(prefix, StringComparison.Ordinal)))
                    continue;
            }
            else if (name.StartsWith("Hidden/", StringComparison.Ordinal))
            {
                continue;
            }

            rows.Add((name, jsonPath, fallback));
        }

        return rows;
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
                DefTex: TryCloneProperty(pr, "m_DefTexture")));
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

    private static string MakeSlug(string shaderName) =>
        shaderName.Replace("/", "__", StringComparison.Ordinal).Replace(" ", "_", StringComparison.Ordinal);

    private static string? TryGetString(JsonElement el, string prop) =>
        el.TryGetProperty(prop, out var val) && val.ValueKind == JsonValueKind.String ? val.GetString() : null;

    private static int? TryGetInt(JsonElement el, string prop) =>
        el.TryGetProperty(prop, out var val) && val.ValueKind == JsonValueKind.Number ? val.GetInt32() : null;

    private static JsonElement? TryCloneProperty(JsonElement el, string prop) =>
        el.TryGetProperty(prop, out var val) ? val.Clone() : null;

    private static JsonElement? TryCloneNested(JsonElement el, string prop1, string prop2) =>
        el.TryGetProperty(prop1, out var mid) && mid.TryGetProperty(prop2, out var val) ? val.Clone() : null;
}
