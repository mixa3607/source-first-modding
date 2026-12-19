using JetBrains.Annotations;
using Microsoft.Extensions.Logging;
using Sfm.Common.Services;
using Sfm.Common.Services.Addressables;
using Sfm.Common.Services.Serialization;
using Sfm.Tools.Services.Unity.Addressables;
using Sfm.Tools.Services.Unity.Project;

namespace Sfm.Tools.Commands.Unity;

internal sealed record UnityAddressablesDecodeOptions(
    string CatalogPath,
    string ProjectDir,
    string OutManifestPath,
    bool DryRun);

[UsedImplicitly(ImplicitUseTargetFlags.WithMembers)]
internal sealed record UnityAddressablesDecodeResult(
    string CatalogPath,
    string ProjectDir,
    string OutManifestPath,
    bool DryRun,
    string? LocalizationSettingsPath,
    int CatalogEntries,
    int MatchedEntries,
    int UnmatchedEntries,
    List<string> UnmatchedSamples);

internal sealed class UnityAddressablesDecodeService(
    ISerializationService serializer,
    IUnityProjectFiles projectFiles,
    IAddressablesCatalogReader catalogReader,
    IAddressablesCatalogResolver catalogResolver,
    ILogger<UnityAddressablesDecodeService> logger)
{
    private readonly ISerializationService _serializer = serializer;
    private readonly IUnityProjectFiles _projectFiles = projectFiles;
    private readonly IAddressablesCatalogReader _catalogReader = catalogReader;
    private readonly IAddressablesCatalogResolver _catalogResolver = catalogResolver;
    private readonly ILogger<UnityAddressablesDecodeService> _logger = logger;

    public UnityAddressablesDecodeResult Decode(UnityAddressablesDecodeOptions options)
    {
        var catalogPath = Path.GetFullPath(options.CatalogPath);
        if (!File.Exists(catalogPath))
            throw new FileNotFoundException($"Addressables catalog.json not found: '{catalogPath}'.", catalogPath);

        var (projectDir, assetsDir) = _projectFiles.ResolveProjectDirs(options.ProjectDir);

        var outManifestPath = Path.GetFullPath(options.OutManifestPath);
        var catalog = _catalogReader.Read(catalogPath);
        var resolution = _catalogResolver.Resolve(catalog, projectDir, assetsDir);

        if (!options.DryRun)
            FileOps.WriteAllTextUtf8(outManifestPath, _serializer.Serialize(resolution.Manifest));

        _logger.LogInformation(
            "Unity decode-addressables ({Mode}): matched={Matched}, unmatched={Unmatched}",
            options.DryRun ? "dry-run" : "apply",
            resolution.Manifest.Entries.Count,
            resolution.UnmatchedEntries);

        return new UnityAddressablesDecodeResult(
            CatalogPath: catalogPath,
            ProjectDir: projectDir,
            OutManifestPath: outManifestPath,
            DryRun: options.DryRun,
            LocalizationSettingsPath: resolution.Manifest.LocalizationSettingsPath,
            CatalogEntries: catalog.Entries.Count,
            MatchedEntries: resolution.Manifest.Entries.Count,
            UnmatchedEntries: resolution.UnmatchedEntries,
            UnmatchedSamples: resolution.UnmatchedSamples);
    }
}
