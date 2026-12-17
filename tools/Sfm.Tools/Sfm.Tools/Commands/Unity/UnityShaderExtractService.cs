using System.Text;
using System.Text.Json;
using JetBrains.Annotations;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;
using Sfm.Tools.Services;
using Sfm.Tools.Services.Serialization;
using Sfm.Tools.Services.Unity.Shaders;

namespace Sfm.Tools.Commands.Unity;

internal sealed record UnityShaderExtractOptions(
    string UnityDbPath,
    string PrimaryRoot,
    string OutDir,
    IReadOnlyList<string> NamePrefixes,
    string? DecompilerPath);

[UsedImplicitly(ImplicitUseTargetFlags.WithMembers)]
internal sealed record UnityShaderExtractSummary(
    string Name,
    string Slug,
    int PropsCount,
    int PassesCount,
    int VariantsCount,
    List<string> Pass0PsVariants);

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
    IRepoManager repoManager,
    ISerializationService serializer,
    IUnityShaderDumpParser dumpParser,
    IUnityShaderDecompilerRunner decompilerRunner,
    IUnityShaderHlslAnnotator hlslAnnotator,
    ILogger<UnityShaderExtractService> logger)
{
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    private readonly IRepoManager _repoManager = repoManager;
    private readonly ISerializationService _serializer = serializer;
    private readonly IUnityShaderDumpParser _dumpParser = dumpParser;
    private readonly IUnityShaderDecompilerRunner _decompilerRunner = decompilerRunner;
    private readonly IUnityShaderHlslAnnotator _hlslAnnotator = hlslAnnotator;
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

            var parsed = _dumpParser.Parse(doc.RootElement, name, fallback);
            parseErrors += parsed.ParseErrors;
            vsWithCbs += parsed.VsWithConstantBuffers;

            var slug = _dumpParser.MakeSlug(name);
            var shaderDir = Path.Combine(outDir, slug);
            Directory.CreateDirectory(shaderDir);

            foreach (var variant in parsed.DxbcVariants)
            {
                var dxbcPath = Path.Combine(shaderDir, variant.FileName);
                await File.WriteAllBytesAsync(dxbcPath, variant.Dxbc, cancellationToken);
                dxbcTasks.Add((dxbcPath, variant.Params));
            }

            var metaJson = _serializer.Serialize(parsed.Meta);
            await File.WriteAllTextAsync(Path.Combine(shaderDir, "meta.json"), metaJson, Utf8NoBom,
                cancellationToken);

            var p0Ps = parsed.Meta.Passes.Count > 0
                ? parsed.Meta.Passes[0].Variants.Where(v => v.Stage == "ps").Select(v => v.Tag).ToList()
                : [];
            summaries.Add(new UnityShaderExtractSummary(
                name, slug, parsed.Meta.Props.Count, parsed.Meta.Passes.Count, parsed.VariantsCount, p0Ps));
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
                var hlslPath = _decompilerRunner.ReplaceDxbcSuffix(dxbcPath, ".3dmigoto.hlsl");
                if (!File.Exists(hlslPath))
                    continue;

                var hlsl = await File.ReadAllTextAsync(hlslPath, Encoding.UTF8, cancellationToken);
                var annotated = _hlslAnnotator.AnnotateHlsl(hlsl, parameters);
                var annotatedPath = _decompilerRunner.ReplaceDxbcSuffix(dxbcPath, ".annotated.hlsl");
                await File.WriteAllTextAsync(annotatedPath, annotated, Utf8NoBom, cancellationToken);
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
}
