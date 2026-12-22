using JetBrains.Annotations;
using Microsoft.Extensions.Logging;
using Sfm.Common.Services.Config;
using Sfm.Tools.Services.Unity.Shaders;

namespace Sfm.Tools.Commands.Unity;

internal sealed record UnityShaderMigrateOptions(
    string? OverridesDir,
    string? UnityDbPath,
    string? PrimaryRoot,
    bool DryRun,
    string? RepoRootOrStartPath);

[UsedImplicitly(ImplicitUseTargetFlags.WithMembers)]
internal sealed record UnityShaderMigrateResult(
    string OverridesDir,
    string StaleDir,
    bool DryRun,
    int TotalChecked,
    List<string> KeptUnchanged,
    List<string> UpdatedBindings,
    List<string> StashedStale,
    List<string> DeletedUpstream);

internal sealed class UnityShaderMigrateService(
    RepoConfigService configService,
    UnityShaderOverrideStore store,
    ILogger<UnityShaderMigrateService> logger)
{
    private readonly RepoConfigService _configService = configService;
    private readonly UnityShaderOverrideStore _store = store;
    private readonly ILogger<UnityShaderMigrateService> _logger = logger;

    public UnityShaderMigrateResult Migrate(UnityShaderMigrateOptions options)
    {
        var (overridesDir, unityDbPath, primaryRoot) = ResolvePaths(options);
        if (!File.Exists(unityDbPath))
            throw new FileNotFoundException($"Unity assets SQLite DB not found: '{unityDbPath}'.", unityDbPath);
        if (!Directory.Exists(primaryRoot))
            throw new DirectoryNotFoundException($"Primary root directory not found: '{primaryRoot}'.");

        var staleDir = ResolveStaleDir(overridesDir);
        var entries = _store.LoadOverrides(overridesDir);
        if (entries.Count == 0)
        {
            _logger.LogInformation("No shader overrides found under '{OverridesDir}'.", overridesDir);
            return new UnityShaderMigrateResult(overridesDir, staleDir, options.DryRun, 0, [], [], [], []);
        }

        var dbByName = UnityShaderHash.QueryShaderRecords(unityDbPath)
            .ToDictionary(r => r.Name, StringComparer.Ordinal);

        var keptUnchanged = new List<string>();
        var updatedBindings = new List<string>();
        var stashedStale = new List<string>();
        var deletedUpstream = new List<string>();

        foreach (var entry in entries)
        {
            var sidecar = entry.Sidecar;
            if (!dbByName.TryGetValue(sidecar.ShaderName, out var dbRec))
            {
                deletedUpstream.Add(sidecar.ShaderName);
                if (!options.DryRun)
                    MoveToStale(entry, staleDir);
                continue;
            }

            var fullJsonPath = Path.Combine(primaryRoot, dbRec.JsonPath);
            if (!File.Exists(fullJsonPath))
                throw new FileNotFoundException($"Shader JSON dump not found: '{fullJsonPath}'.", fullJsonPath);

            var currentSha = UnityShaderHash.ComputeSourceSha256FromFile(fullJsonPath);
            if (!string.Equals(currentSha, sidecar.SourceSha256, StringComparison.OrdinalIgnoreCase))
            {
                stashedStale.Add(sidecar.ShaderName);
                if (!options.DryRun)
                    MoveToStale(entry, staleDir);
                continue;
            }

            keptUnchanged.Add(sidecar.ShaderName);
            var guidChanged = !string.Equals(dbRec.Guid, sidecar.Guid, StringComparison.OrdinalIgnoreCase);
            var pathChanged = !string.Equals(dbRec.AssetPath, sidecar.AssetPath, StringComparison.Ordinal);
            if (guidChanged || pathChanged)
            {
                updatedBindings.Add(sidecar.ShaderName);
                if (!options.DryRun)
                {
                    _store.WriteSidecar(
                        entry.SidecarPath,
                        sidecar with { Guid = dbRec.Guid, AssetPath = dbRec.AssetPath });
                }
            }
        }

        _logger.LogInformation(
            "Migrated {Total} shader overrides: kept={Kept}, updatedBindings={Updated}, stale={Stale}, deleted={Deleted} (dryRun={DryRun})",
            entries.Count, keptUnchanged.Count, updatedBindings.Count, stashedStale.Count, deletedUpstream.Count, options.DryRun);

        return new UnityShaderMigrateResult(
            OverridesDir: overridesDir,
            StaleDir: staleDir,
            DryRun: options.DryRun,
            TotalChecked: entries.Count,
            KeptUnchanged: keptUnchanged,
            UpdatedBindings: updatedBindings,
            StashedStale: stashedStale,
            DeletedUpstream: deletedUpstream);
    }

    private (string OverridesDir, string UnityDbPath, string PrimaryRoot) ResolvePaths(UnityShaderMigrateOptions options)
    {
        ResolvedConfig? config = null;
        if (string.IsNullOrWhiteSpace(options.OverridesDir) || string.IsNullOrWhiteSpace(options.UnityDbPath))
            config = _configService.Load(options.RepoRootOrStartPath);

        string overridesDir;
        if (!string.IsNullOrWhiteSpace(options.OverridesDir))
        {
            overridesDir = Path.GetFullPath(options.OverridesDir);
        }
        else if (config!.TryBind<string>("datasets.reconstructedShadersRoot", out var configuredOverrides) &&
                 !string.IsNullOrWhiteSpace(configuredOverrides))
        {
            overridesDir = config.ResolvePath(configuredOverrides);
        }
        else
        {
            overridesDir = Path.Combine(config.RepoRoot, "extracted", "reconstructed-shaders", "overrides");
        }

        string unityDbPath;
        if (!string.IsNullOrWhiteSpace(options.UnityDbPath))
        {
            unityDbPath = Path.GetFullPath(options.UnityDbPath);
        }
        else if (config!.TryBind<string>("datasets.unityDatabase", out var configuredDb) &&
                 !string.IsNullOrWhiteSpace(configuredDb))
        {
            unityDbPath = config.ResolvePath(configuredDb);
        }
        else
        {
            unityDbPath = Path.Combine(config.RepoRoot, "extracted", "unity-assets", "output", "unity-assets.sqlite");
        }

        var primaryRoot = !string.IsNullOrWhiteSpace(options.PrimaryRoot)
            ? Path.GetFullPath(options.PrimaryRoot)
            : Path.GetDirectoryName(unityDbPath)!;

        return (overridesDir, unityDbPath, primaryRoot);
    }

    private static string ResolveStaleDir(string overridesDir)
    {
        var trimmed = Path.TrimEndingDirectorySeparator(Path.GetFullPath(overridesDir));
        var parent = Path.GetDirectoryName(trimmed) ?? trimmed;
        return Path.Combine(parent, "stale");
    }

    private static void MoveToStale(ShaderOverrideEntry entry, string staleDir)
    {
        Directory.CreateDirectory(staleDir);
        var shaderDest = Path.Combine(staleDir, Path.GetFileName(entry.ShaderPath));
        var sidecarDest = Path.Combine(staleDir, Path.GetFileName(entry.SidecarPath));
        File.Move(entry.ShaderPath, shaderDest, overwrite: true);
        File.Move(entry.SidecarPath, sidecarDest, overwrite: true);
    }
}
