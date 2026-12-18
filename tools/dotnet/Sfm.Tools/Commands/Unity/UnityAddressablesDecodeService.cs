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
    bool RemapGuids,
    bool DryRun);

[UsedImplicitly(ImplicitUseTargetFlags.WithMembers)]
internal sealed record UnityAddressablesDecodeResult(
    string CatalogPath,
    string ProjectDir,
    string OutManifestPath,
    bool DryRun,
    bool RemapGuids,
    string? LocalizationSettingsPath,
    int CatalogEntries,
    int MatchedEntries,
    int AudioFallbackMatches,
    int UnmatchedEntries,
    int GuidRemapPairs,
    int YamlFilesModified,
    int YamlGuidsRemapped,
    List<string> UnmatchedSamples);

internal sealed class UnityAddressablesDecodeService(
    ISerializationService serializer,
    IUnityProjectFiles projectFiles,
    IAddressablesCatalogReader catalogReader,
    IAddressablesCatalogResolver catalogResolver,
    IAddressablesGuidRemapper guidRemapper,
    ILogger<UnityAddressablesDecodeService> logger)
{
    private readonly ISerializationService _serializer = serializer;
    private readonly IUnityProjectFiles _projectFiles = projectFiles;
    private readonly IAddressablesCatalogReader _catalogReader = catalogReader;
    private readonly IAddressablesCatalogResolver _catalogResolver = catalogResolver;
    private readonly IAddressablesGuidRemapper _guidRemapper = guidRemapper;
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

        var yamlFilesModified = 0;
        var yamlGuidsRemapped = 0;
        if (options.RemapGuids && resolution.CatalogToNewGuid.Count > 0)
        {
            (yamlFilesModified, yamlGuidsRemapped) = RemapYamlGuidStrings(
                projectDir, assetsDir, resolution.CatalogToNewGuid, options.DryRun);
        }

        _logger.LogInformation(
            "Unity decode-addressables ({Mode}): matched={Matched} (audioFallback={Audio}), unmatched={Unmatched}, guidPairs={Pairs}, yamlModified={Modified}, yamlGuidsRemapped={Remapped}",
            options.DryRun ? "dry-run" : "apply",
            resolution.Manifest.Entries.Count,
            resolution.AudioFallbackMatches,
            resolution.UnmatchedEntries,
            resolution.CatalogToNewGuid.Count,
            yamlFilesModified,
            yamlGuidsRemapped);

        return new UnityAddressablesDecodeResult(
            CatalogPath: catalogPath,
            ProjectDir: projectDir,
            OutManifestPath: outManifestPath,
            DryRun: options.DryRun,
            RemapGuids: options.RemapGuids,
            LocalizationSettingsPath: resolution.Manifest.LocalizationSettingsPath,
            CatalogEntries: catalog.Entries.Count,
            MatchedEntries: resolution.Manifest.Entries.Count,
            AudioFallbackMatches: resolution.AudioFallbackMatches,
            UnmatchedEntries: resolution.UnmatchedEntries,
            GuidRemapPairs: resolution.CatalogToNewGuid.Count,
            YamlFilesModified: yamlFilesModified,
            YamlGuidsRemapped: yamlGuidsRemapped,
            UnmatchedSamples: resolution.UnmatchedSamples);
    }

    private (int FilesModified, int GuidsRemapped) RemapYamlGuidStrings(
        string projectDir,
        string assetsDir,
        IReadOnlyDictionary<string, string> catalogToNewGuid,
        bool dryRun)
    {
        var guidsRemapped = 0;
        var batchStats = _projectFiles.ProcessYamlFiles(
            projectDir,
            [assetsDir],
            _projectFiles.AllYamlExtensions,
            dryRun,
            (_, yaml) => guidsRemapped += _guidRemapper.RemapFile(yaml, catalogToNewGuid));

        return (batchStats.FilesModified, guidsRemapped);
    }
}
