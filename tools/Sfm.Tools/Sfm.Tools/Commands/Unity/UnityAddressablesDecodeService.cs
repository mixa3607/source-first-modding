using System.Text;
using JetBrains.Annotations;
using Microsoft.Extensions.Logging;
using Sfm.Tools.Services.Serialization;
using Sfm.Tools.Services.Unity.Addressables;
using Sfm.Tools.Services.Unity.Project;
using Sfm.Tools.Services.Unity.Yaml;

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
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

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

        var projectDir = Path.GetFullPath(options.ProjectDir);
        var assetsDir = Path.Combine(projectDir, "Assets");
        if (!Directory.Exists(assetsDir))
            throw new DirectoryNotFoundException($"Unity project Assets directory not found: '{assetsDir}'.");

        var outManifestPath = Path.GetFullPath(options.OutManifestPath);
        var catalog = _catalogReader.Read(catalogPath);
        var resolution = _catalogResolver.Resolve(catalog, projectDir, assetsDir);

        if (!options.DryRun)
        {
            var outDir = Path.GetDirectoryName(outManifestPath);
            if (!string.IsNullOrEmpty(outDir))
                Directory.CreateDirectory(outDir);
            File.WriteAllText(outManifestPath, _serializer.Serialize(resolution.Manifest), Utf8NoBom);
        }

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
        var filesModified = 0;
        var guidsRemapped = 0;

        foreach (var fullPath in _projectFiles.EnumerateYamlFiles(assetsDir, _projectFiles.AllYamlExtensions))
        {
            if (_projectFiles.IsSkippableNonScriptAsset(fullPath))
                continue;

            if (!UnityYamlFile.TryLoad(fullPath, out var yaml) || yaml is null)
                continue;

            guidsRemapped += _guidRemapper.RemapFile(yaml, catalogToNewGuid);
            if (!yaml.IsModified)
                continue;

            filesModified++;
            if (!dryRun)
                _projectFiles.WriteFileSafely(projectDir, fullPath, yaml.ToYamlString());
        }

        return (filesModified, guidsRemapped);
    }
}
