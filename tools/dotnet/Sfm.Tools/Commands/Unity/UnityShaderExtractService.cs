using System.Text;
using System.Text.Json;
using JetBrains.Annotations;
using Microsoft.Extensions.Logging;
using Sfm.Common.Services;
using Sfm.Common.Services.Config;
using Sfm.Common.Services.Serialization;
using Sfm.Tools.Services.Unity;
using Sfm.Tools.Services.Unity.Shaders;

namespace Sfm.Tools.Commands.Unity;

internal sealed record UnityShaderExtractOptions(
    string UnityDbPath,
    string PrimaryRoot,
    string OutDir,
    IReadOnlyList<string> NamePrefixes,
    string? DecompilerPath,
    IReadOnlyList<string>? ExactNames = null,
    IReadOnlyList<string>? Guids = null,
    bool NoDecompile = false);

[UsedImplicitly(ImplicitUseTargetFlags.WithMembers)]
internal sealed record UnityShaderExtractSummary(
    string Name,
    string Slug,
    int PropsCount,
    int PassesCount,
    int VariantsCount,
    List<string> Pass0PsVariants,
    string SourceSha256,
    string? Guid,
    string? AssetPath);

[UsedImplicitly(ImplicitUseTargetFlags.WithMembers)]
internal sealed record UnityShaderExtractResult(
    string OutDir,
    int ShadersExtracted,
    int DxbcExtracted,
    int ParseErrors,
    int VsWithConstantBuffers,
    int DecompiledOk,
    int DecompiledFailed,
    int AnnotatedCount,
    string? DecompilerUsed,
    List<UnityShaderExtractSummary> Shaders);

internal sealed class UnityShaderExtractService(
    RepoConfigService configService,
    SerializationService serializer,
    UnityShaderDumpParser dumpParser,
    UnityShaderDecompilerRunner decompilerRunner,
    UnityShaderHlslAnnotator hlslAnnotator,
    ILogger<UnityShaderExtractService> logger)
{
    private readonly RepoConfigService _configService = configService;
    private readonly SerializationService _serializer = serializer;
    private readonly UnityShaderDumpParser _dumpParser = dumpParser;
    private readonly UnityShaderDecompilerRunner _decompilerRunner = decompilerRunner;
    private readonly UnityShaderHlslAnnotator _hlslAnnotator = hlslAnnotator;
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

        var decompilerPath = options.NoDecompile
            ? null
            : UnityToolPaths.ResolveDecompilerPath(
                _configService,
                options.DecompilerPath,
                Path.GetDirectoryName(dbPath),
                throwIfExplicitMissing: true);
        var shaderRows = QueryShaders(dbPath, primaryRoot, options.NamePrefixes, options.ExactNames ?? [], options.Guids ?? []);

        var dxbcTasks = new List<(string DxbcPath, ShaderSubProgramParams Params)>();
        var summaries = new List<UnityShaderExtractSummary>();
        var usedSlugs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var parseErrors = 0;
        var vsWithCbs = 0;

        foreach (var row in shaderRows)
        {
            var fullJsonPath = Path.Combine(primaryRoot, row.JsonPath);
            if (!File.Exists(fullJsonPath))
                throw new FileNotFoundException($"Shader JSON dump not found: '{fullJsonPath}'.", fullJsonPath);

            using var doc = JsonDocument.Parse(
                await File.ReadAllTextAsync(fullJsonPath, Encoding.UTF8, cancellationToken));

            var sourceSha256 = UnityShaderHash.ComputeSourceSha256(doc.RootElement);
            var parsed = _dumpParser.Parse(doc.RootElement, row.Name, row.Fallback);
            parseErrors += parsed.ParseErrors;
            vsWithCbs += parsed.VsWithConstantBuffers;

            var slug = _dumpParser.MakeSlug(
                row.Name,
                disambiguate: row.IsDuplicateName,
                guid: row.Guid,
                sourceSha256: sourceSha256);
            if (!usedSlugs.Add(slug))
            {
                var shaSuffix = sourceSha256.Length >= 8 ? sourceSha256[..8].ToLowerInvariant() : "dup";
                var candidate = $"{_dumpParser.MakeSlug(row.Name)}__{shaSuffix}";
                var counter = 2;
                while (!usedSlugs.Add(candidate))
                    candidate = $"{_dumpParser.MakeSlug(row.Name)}__{shaSuffix}_{counter++}";
                slug = candidate;
            }

            var shaderDir = Path.Combine(outDir, slug);
            Directory.CreateDirectory(shaderDir);

            foreach (var variant in parsed.DxbcVariants)
            {
                var dxbcPath = Path.Combine(shaderDir, variant.FileName);
                await File.WriteAllBytesAsync(dxbcPath, variant.Dxbc, cancellationToken);
                dxbcTasks.Add((dxbcPath, variant.Params));
            }

            var enrichedMeta = parsed.Meta with
            {
                SourceSha256 = sourceSha256,
                Guid = row.Guid,
                AssetPath = row.AssetPath,
            };
            var metaJson = _serializer.Serialize(enrichedMeta);
            await File.WriteAllTextAsync(Path.Combine(shaderDir, "meta.json"), metaJson, FileOps.Utf8NoBom,
                cancellationToken);

            var p0Ps = parsed.Meta.Passes.Count > 0
                ? parsed.Meta.Passes[0].Variants.Where(v => v.Stage == "ps").Select(v => v.Tag).ToList()
                : [];
            summaries.Add(new UnityShaderExtractSummary(
                row.Name, slug, parsed.Meta.Props.Count, parsed.Meta.Passes.Count, parsed.VariantsCount, p0Ps,
                sourceSha256, row.Guid, row.AssetPath));
        }

        var decompiledOk = 0;
        var decompiledFail = 0;
        var annotatedCount = 0;

        if (decompilerPath is not null && dxbcTasks.Count > 0)
        {
            (decompiledOk, decompiledFail) = await _decompilerRunner.DecompileBatchAsync(
                decompilerPath,
                dxbcTasks.Select(t => t.DxbcPath).ToList(),
                cancellationToken);

            foreach (var (dxbcPath, parameters) in dxbcTasks)
            {
                var hlslPath = UnityShaderFileNames.ReplaceDxbcSuffix(
                    dxbcPath, UnityShaderFileNames.DecompiledHlslSuffix);
                if (!File.Exists(hlslPath))
                    continue;

                var hlsl = await File.ReadAllTextAsync(hlslPath, Encoding.UTF8, cancellationToken);
                var annotated = _hlslAnnotator.AnnotateHlsl(hlsl, parameters);
                var annotatedPath = UnityShaderFileNames.ReplaceDxbcSuffix(
                    dxbcPath, UnityShaderFileNames.AnnotatedHlslSuffix);
                await File.WriteAllTextAsync(annotatedPath, annotated, FileOps.Utf8NoBom, cancellationToken);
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

    private static List<UnityShaderDbRecord> QueryShaders(
        string dbPath,
        string primaryRoot,
        IReadOnlyList<string> namePrefixes,
        IReadOnlyList<string> exactNames,
        IReadOnlyList<string> guids)
    {
        var exactSet = exactNames.Count > 0
            ? new HashSet<string>(exactNames, StringComparer.Ordinal)
            : null;
        var guidSet = guids.Count > 0
            ? new HashSet<string>(guids, StringComparer.OrdinalIgnoreCase)
            : null;
        var hasFilters = namePrefixes.Count > 0 || exactSet is not null || guidSet is not null;

        var rows = new List<UnityShaderDbRecord>();
        foreach (var rec in UnityShaderIndexRepository.QueryShaderRecords(dbPath, primaryRoot))
        {
            if (hasFilters)
            {
                var matchedExact = exactSet is not null && exactSet.Contains(rec.Name);
                var matchedPrefix = namePrefixes.Any(prefix => rec.Name.StartsWith(prefix, StringComparison.Ordinal));
                var matchedGuid = guidSet is not null && !string.IsNullOrWhiteSpace(rec.Guid) && guidSet.Contains(rec.Guid);
                if (!matchedExact && !matchedPrefix && !matchedGuid)
                    continue;
            }
            else if (rec.Name.StartsWith("Hidden/", StringComparison.Ordinal))
            {
                continue;
            }

            rows.Add(rec);
        }

        return rows;
    }
}
