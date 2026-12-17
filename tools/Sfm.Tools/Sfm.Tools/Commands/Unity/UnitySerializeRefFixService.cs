using JetBrains.Annotations;
using Microsoft.Extensions.Logging;
using Sfm.Tools.Services.Unity.Project;
using Sfm.Tools.Services.Unity.Yaml;

namespace Sfm.Tools.Commands.Unity;

internal sealed record UnitySerializeRefFixOptions(string ProjectDir, bool DryRun);

[UsedImplicitly(ImplicitUseTargetFlags.WithMembers)]
internal sealed record UnitySerializeRefFixResult(
    string ProjectDir,
    bool DryRun,
    int FilesScanned,
    int FilesModified,
    int BlocksConverted,
    int EmptyRefIdsRemoved,
    int EntriesConverted);

internal sealed class UnitySerializeRefFixService(
    IUnityProjectFiles projectFiles,
    IUnitySerializeRefConverter serializeRefConverter,
    ILogger<UnitySerializeRefFixService> logger)
{
    private readonly IUnityProjectFiles _projectFiles = projectFiles;
    private readonly IUnitySerializeRefConverter _serializeRefConverter = serializeRefConverter;
    private readonly ILogger<UnitySerializeRefFixService> _logger = logger;

    public UnitySerializeRefFixResult Fix(UnitySerializeRefFixOptions options)
    {
        var projectDir = Path.GetFullPath(options.ProjectDir);
        var assetsDir = Path.Combine(projectDir, "Assets");
        if (!Directory.Exists(assetsDir))
            throw new DirectoryNotFoundException($"Unity project Assets directory not found: '{assetsDir}'.");

        var filesScanned = 0;
        var filesModified = 0;
        var blocksConverted = 0;
        var emptyRemoved = 0;
        var entriesConverted = 0;

        foreach (var fullPath in _projectFiles.EnumerateYamlFiles(
                     assetsDir, _projectFiles.SerializeRefExtensions))
        {
            if (_projectFiles.IsSkippableNonScriptAsset(fullPath))
                continue;

            filesScanned++;
            if (!UnityYamlFile.TryLoad(fullPath, out var yaml) || yaml is null)
                continue;

            var stats = _serializeRefConverter.Convert(yaml);
            if (!stats.Changed)
                continue;

            filesModified++;
            blocksConverted += stats.BlocksConverted;
            emptyRemoved += stats.EmptyRefIdsRemoved;
            entriesConverted += stats.EntriesConverted;

            if (!options.DryRun)
                _projectFiles.WriteFileSafely(projectDir, fullPath, yaml.ToYamlString());
        }

        _logger.LogInformation(
            "Unity fix-serialize-refs ({Mode}) on '{Project}': scanned={Scanned}, modified={Modified}, blocks={Blocks}, entries={Entries}, emptyRemoved={Empty}",
            options.DryRun ? "dry-run" : "apply",
            projectDir,
            filesScanned,
            filesModified,
            blocksConverted,
            entriesConverted,
            emptyRemoved);

        return new UnitySerializeRefFixResult(
            ProjectDir: projectDir,
            DryRun: options.DryRun,
            FilesScanned: filesScanned,
            FilesModified: filesModified,
            BlocksConverted: blocksConverted,
            EmptyRefIdsRemoved: emptyRemoved,
            EntriesConverted: entriesConverted);
    }
}
