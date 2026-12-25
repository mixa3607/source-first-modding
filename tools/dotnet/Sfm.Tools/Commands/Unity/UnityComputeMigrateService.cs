using JetBrains.Annotations;
using Microsoft.Extensions.Logging;
using Sfm.Common.Services.Config;
using Sfm.Tools.Services.Unity.Shaders;

namespace Sfm.Tools.Commands.Unity;

internal sealed record UnityComputeMigrateOptions(
    string? OverridesDir,
    string? UnityDbPath,
    string? ExportedProjectDir,
    bool DryRun,
    string? RepoRootOrStartPath);

[UsedImplicitly(ImplicitUseTargetFlags.WithMembers)]
internal sealed record UnityComputeMigrateResult(
    string OverridesDir,
    string StaleDir,
    bool DryRun,
    int TotalChecked,
    List<string> KeptUnchanged,
    List<string> UpdatedBindings,
    List<string> StashedStale,
    List<string> DeletedUpstream);

internal sealed class UnityComputeMigrateService(
    RepoConfigService configService,
    UnityComputeOverrideStore store,
    ILogger<UnityComputeMigrateService> logger)
{
    private readonly RepoConfigService _configService = configService;
    private readonly UnityComputeOverrideStore _store = store;
    private readonly ILogger<UnityComputeMigrateService> _logger = logger;

    public UnityComputeMigrateResult Migrate(UnityComputeMigrateOptions options)
    {
        var (overridesDir, unityDbPath, exportedProjectDir) = ResolvePaths(options);
        if (!File.Exists(unityDbPath))
            throw new FileNotFoundException($"Unity assets SQLite DB not found: '{unityDbPath}'.", unityDbPath);
        if (!Directory.Exists(exportedProjectDir))
            throw new DirectoryNotFoundException($"ExportedProject directory not found: '{exportedProjectDir}'.");

        var staleDir = UnityComputeOverrideStore.ResolveStaleDir(overridesDir);
        var entries = _store.LoadOverrides(overridesDir);
        if (entries.Count == 0)
        {
            _logger.LogInformation("No compute shader overrides found under '{OverridesDir}'.", overridesDir);
            return new UnityComputeMigrateResult(overridesDir, staleDir, options.DryRun, 0, [], [], [], []);
        }

        var nameCounts = entries
            .GroupBy(e => e.Sidecar.ComputeName, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.Count(), StringComparer.Ordinal);
        string FormatId(ReconstructedComputeSidecar s) =>
            nameCounts[s.ComputeName] > 1 && !string.IsNullOrWhiteSpace(s.Slug) ? s.Slug : s.ComputeName;

        var keptUnchanged = new List<string>();
        var updatedBindings = new List<string>();
        var stashedStale = new List<string>();
        var deletedUpstream = new List<string>();

        foreach (var inspection in _store.InspectOverrides(entries, unityDbPath, exportedProjectDir))
        {
            var entry = inspection.Entry;
            var sidecar = entry.Sidecar;
            var id = FormatId(sidecar);

            switch (inspection.Status)
            {
                case ComputeOverrideStatus.MissingUpstream:
                    deletedUpstream.Add(id);
                    if (!options.DryRun)
                        MoveToStale(entry, staleDir);
                    break;

                case ComputeOverrideStatus.MissingAsset:
                    throw new FileNotFoundException(
                        $"ComputeShader .asset not found: '{inspection.MissingAssetPath}'.",
                        inspection.MissingAssetPath);

                case ComputeOverrideStatus.Stale:
                    stashedStale.Add(id);
                    if (!options.DryRun)
                        MoveToStale(entry, staleDir);
                    break;

                case ComputeOverrideStatus.Valid:
                    keptUnchanged.Add(id);
                    var dbRec = inspection.DbRecord!;
                    var guidChanged = !string.Equals(dbRec.Guid, sidecar.Guid, StringComparison.OrdinalIgnoreCase);
                    var pathChanged = !string.Equals(dbRec.AssetPath, sidecar.AssetPath, StringComparison.Ordinal);
                    if (guidChanged || pathChanged)
                    {
                        updatedBindings.Add(id);
                        if (!options.DryRun)
                        {
                            _store.WriteSidecar(
                                entry.SidecarPath,
                                sidecar with { Guid = dbRec.Guid, AssetPath = dbRec.AssetPath });
                        }
                    }

                    break;
            }
        }

        _logger.LogInformation(
            "Migrated {Total} compute overrides: kept={Kept}, updatedBindings={Updated}, stale={Stale}, deleted={Deleted} (dryRun={DryRun})",
            entries.Count, keptUnchanged.Count, updatedBindings.Count, stashedStale.Count, deletedUpstream.Count, options.DryRun);

        return new UnityComputeMigrateResult(
            OverridesDir: overridesDir,
            StaleDir: staleDir,
            DryRun: options.DryRun,
            TotalChecked: entries.Count,
            KeptUnchanged: keptUnchanged,
            UpdatedBindings: updatedBindings,
            StashedStale: stashedStale,
            DeletedUpstream: deletedUpstream);
    }

    private (string OverridesDir, string UnityDbPath, string ExportedProjectDir) ResolvePaths(UnityComputeMigrateOptions options)
    {
        ResolvedConfig? config = null;
        if (string.IsNullOrWhiteSpace(options.OverridesDir) ||
            string.IsNullOrWhiteSpace(options.UnityDbPath) ||
            string.IsNullOrWhiteSpace(options.ExportedProjectDir))
        {
            config = _configService.Load(options.RepoRootOrStartPath);
        }

        string overridesDir;
        if (!string.IsNullOrWhiteSpace(options.OverridesDir))
        {
            overridesDir = Path.GetFullPath(options.OverridesDir);
        }
        else if (config!.TryBind<string>("datasets.reconstructedShadersRoot", out var configuredShaders) &&
                 !string.IsNullOrWhiteSpace(configuredShaders))
        {
            overridesDir = UnityComputeOverrideStore.ResolveComputesDirFromShaderOverrides(config.ResolvePath(configuredShaders));
        }
        else
        {
            overridesDir = Path.Combine(config.RepoRoot, "extracted", "reconstructed-shaders", "computes");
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
            throw new ConfigUsageException("Missing 'datasets.unityDatabase' in game.yaml (or --unity-db).");
        }

        string exportedProjectDir;
        if (!string.IsNullOrWhiteSpace(options.ExportedProjectDir))
        {
            exportedProjectDir = Path.GetFullPath(options.ExportedProjectDir);
        }
        else if (config is not null &&
                 config.TryBind<string>("datasets.exportedProjectDir", out var configuredExported) &&
                 !string.IsNullOrWhiteSpace(configuredExported))
        {
            exportedProjectDir = config.ResolvePath(configuredExported);
        }
        else
        {
            exportedProjectDir = Path.Combine(Path.GetDirectoryName(unityDbPath)!, "unity-project", "ExportedProject");
        }

        return (overridesDir, unityDbPath, exportedProjectDir);
    }

    private static void MoveToStale(ComputeOverrideEntry entry, string staleDir)
    {
        Directory.CreateDirectory(staleDir);
        var computeDest = Path.Combine(staleDir, Path.GetFileName(entry.ComputePath));
        var sidecarDest = Path.Combine(staleDir, Path.GetFileName(entry.SidecarPath));
        File.Move(entry.ComputePath, computeDest, overwrite: true);
        File.Move(entry.SidecarPath, sidecarDest, overwrite: true);
    }
}
