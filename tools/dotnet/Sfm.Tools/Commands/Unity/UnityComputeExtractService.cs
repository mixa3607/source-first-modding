using System.Text;
using JetBrains.Annotations;
using Microsoft.Extensions.Logging;
using Sfm.Common.Services;
using Sfm.Common.Services.Config;
using Sfm.Common.Services.Serialization;
using Sfm.Tools.Services.Unity;
using Sfm.Tools.Services.Unity.Shaders;

namespace Sfm.Tools.Commands.Unity;

internal sealed record UnityComputeExtractOptions(
    string UnityDbPath,
    string ExportedProjectDir,
    string OutDir,
    IReadOnlyList<string> ExactNames,
    IReadOnlyList<string> NamePrefixes,
    IReadOnlyList<string> Guids,
    string? DecompilerPath,
    bool NoDecompile = false);

[UsedImplicitly(ImplicitUseTargetFlags.WithMembers)]
internal sealed record UnityComputeExtractSummary(
    string Name,
    string Slug,
    int KernelsCount,
    int VariantsCount,
    List<string> KernelNames,
    string SourceSha256,
    string? Guid,
    string AssetPath);

[UsedImplicitly(ImplicitUseTargetFlags.WithMembers)]
internal sealed record UnityComputeExtractResult(
    string OutDir,
    int ComputesExtracted,
    int DxbcExtracted,
    int DecompiledOk,
    int DecompiledFailed,
    int AnnotatedCount,
    string? DecompilerUsed,
    List<UnityComputeExtractSummary> Computes);

internal sealed class UnityComputeExtractService(
    RepoConfigService configService,
    SerializationService serializer,
    UnityShaderDecompilerRunner decompilerRunner,
    UnityShaderHlslAnnotator hlslAnnotator,
    ILogger<UnityComputeExtractService> logger)
{
    private readonly RepoConfigService _configService = configService;
    private readonly SerializationService _serializer = serializer;
    private readonly UnityShaderDecompilerRunner _decompilerRunner = decompilerRunner;
    private readonly UnityShaderHlslAnnotator _hlslAnnotator = hlslAnnotator;
    private readonly ILogger<UnityComputeExtractService> _logger = logger;

    public async Task<UnityComputeExtractResult> ExtractAsync(
        UnityComputeExtractOptions options,
        CancellationToken cancellationToken)
    {
        var dbPath = Path.GetFullPath(options.UnityDbPath);
        if (!File.Exists(dbPath))
            throw new FileNotFoundException($"Unity assets SQLite DB not found: '{dbPath}'.", dbPath);

        var exportedProject = Path.GetFullPath(options.ExportedProjectDir);
        if (!Directory.Exists(exportedProject))
            throw new DirectoryNotFoundException($"ExportedProject directory not found: '{exportedProject}'.");

        var outDir = Path.GetFullPath(options.OutDir);
        Directory.CreateDirectory(outDir);

        var decompilerPath = options.NoDecompile
            ? null
            : UnityToolPaths.ResolveDecompilerPath(
                _configService,
                options.DecompilerPath,
                Path.GetDirectoryName(dbPath),
                throwIfExplicitMissing: true);

        var rows = QueryComputes(dbPath, options.ExactNames, options.NamePrefixes, options.Guids);

        var dxbcTasks = new List<(string DxbcPath, ComputeKernelParams Params, uint[] ThreadGroupSize)>();
        var summaries = new List<UnityComputeExtractSummary>();
        var usedSlugs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var row in rows)
        {
            var fullAssetPath = Path.Combine(exportedProject, row.AssetPath.Replace('/', Path.DirectorySeparatorChar));
            if (!File.Exists(fullAssetPath))
                throw new FileNotFoundException($"ComputeShader .asset file not found: '{fullAssetPath}'.", fullAssetPath);

            var parsed = UnityComputeAssetParser.ParseFile(fullAssetPath);
            var effectiveName = !string.IsNullOrWhiteSpace(parsed.Name) ? parsed.Name : row.Name;

            var slug = UnityComputeAssetParser.MakeSlug(
                effectiveName,
                disambiguate: row.IsDuplicateName,
                guid: row.Guid,
                sourceSha256: parsed.SourceSha256);
            if (!usedSlugs.Add(slug))
            {
                var shaSuffix = parsed.SourceSha256.Length >= 8 ? parsed.SourceSha256[..8].ToLowerInvariant() : "dup";
                var candidate = $"{UnityComputeAssetParser.MakeSlug(effectiveName)}__{shaSuffix}";
                var counter = 2;
                while (!usedSlugs.Add(candidate))
                    candidate = $"{UnityComputeAssetParser.MakeSlug(effectiveName)}__{shaSuffix}_{counter++}";
                slug = candidate;
            }

            var computeDir = Path.Combine(outDir, slug);
            Directory.CreateDirectory(computeDir);

            foreach (var variant in parsed.DxbcVariants)
            {
                var dxbcPath = Path.Combine(computeDir, variant.FileName);
                await File.WriteAllBytesAsync(dxbcPath, variant.Dxbc, cancellationToken);
                dxbcTasks.Add((dxbcPath, variant.Params, variant.ThreadGroupSize));
            }

            var meta = new ComputeExtractMeta(
                Name: effectiveName,
                Slug: slug,
                Guid: row.Guid,
                AssetPath: row.AssetPath,
                SourceSha256: parsed.SourceSha256,
                Kernels: parsed.Kernels);

            var metaJson = _serializer.Serialize(meta);
            await File.WriteAllTextAsync(Path.Combine(computeDir, "meta.json"), metaJson, FileOps.Utf8NoBom,
                cancellationToken);

            summaries.Add(new UnityComputeExtractSummary(
                Name: effectiveName,
                Slug: slug,
                KernelsCount: parsed.Kernels.Count,
                VariantsCount: parsed.VariantCount,
                KernelNames: parsed.Kernels.Select(k => k.Name).ToList(),
                SourceSha256: parsed.SourceSha256,
                Guid: row.Guid,
                AssetPath: row.AssetPath));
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

            foreach (var (dxbcPath, parameters, threadGroupSize) in dxbcTasks)
            {
                var hlslPath = UnityShaderFileNames.ReplaceDxbcSuffix(
                    dxbcPath, UnityShaderFileNames.DecompiledHlslSuffix);
                if (!File.Exists(hlslPath))
                    continue;

                var hlsl = await File.ReadAllTextAsync(hlslPath, Encoding.UTF8, cancellationToken);
                var annotated = _hlslAnnotator.AnnotateComputeHlsl(hlsl, parameters, threadGroupSize);
                var annotatedPath = UnityShaderFileNames.ReplaceDxbcSuffix(
                    dxbcPath, UnityShaderFileNames.AnnotatedHlslSuffix);
                await File.WriteAllTextAsync(annotatedPath, annotated, FileOps.Utf8NoBom, cancellationToken);
                annotatedCount++;
            }
        }

        _logger.LogInformation(
            "Extracted {Computes} compute shaders ({Dxbc} DXBC, decompiled={Ok}/{Total}, annotated={Annotated})",
            summaries.Count, dxbcTasks.Count, decompiledOk, dxbcTasks.Count, annotatedCount);

        return new UnityComputeExtractResult(
            OutDir: outDir,
            ComputesExtracted: summaries.Count,
            DxbcExtracted: dxbcTasks.Count,
            DecompiledOk: decompiledOk,
            DecompiledFailed: decompiledFail,
            AnnotatedCount: annotatedCount,
            DecompilerUsed: decompilerPath,
            Computes: summaries);
    }

    private static List<UnityComputeDbRecord> QueryComputes(
        string dbPath,
        IReadOnlyList<string> exactNames,
        IReadOnlyList<string> namePrefixes,
        IReadOnlyList<string> guids)
    {
        var exactSet = exactNames.Count > 0
            ? new HashSet<string>(exactNames, StringComparer.Ordinal)
            : null;
        var guidSet = guids.Count > 0
            ? new HashSet<string>(guids, StringComparer.OrdinalIgnoreCase)
            : null;
        var hasFilters = exactSet is not null || namePrefixes.Count > 0 || guidSet is not null;

        var rows = new List<UnityComputeDbRecord>();
        foreach (var rec in UnityComputeIndexRepository.QueryComputeRecords(dbPath))
        {
            if (hasFilters)
            {
                var matchedExact = exactSet is not null && exactSet.Contains(rec.Name);
                var matchedPrefix = namePrefixes.Any(prefix => rec.Name.StartsWith(prefix, StringComparison.Ordinal));
                var matchedGuid = guidSet is not null && !string.IsNullOrWhiteSpace(rec.Guid) && guidSet.Contains(rec.Guid);
                if (!matchedExact && !matchedPrefix && !matchedGuid)
                    continue;
            }

            rows.Add(rec);
        }

        return rows;
    }
}
