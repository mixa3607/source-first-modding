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
        var (projectDir, assetsDir) = _projectFiles.ResolveProjectDirs(options.ProjectDir);

        var blocksConverted = 0;
        var emptyRemoved = 0;
        var entriesConverted = 0;

        var batchStats = _projectFiles.ProcessYamlFiles(
            projectDir,
            [assetsDir],
            _projectFiles.SerializeRefExtensions,
            options.DryRun,
            (_, yaml) =>
            {
                var stats = _serializeRefConverter.Convert(yaml);
                if (!stats.Changed)
                    return;

                blocksConverted += stats.BlocksConverted;
                emptyRemoved += stats.EmptyRefIdsRemoved;
                entriesConverted += stats.EntriesConverted;
            });

        var filesScanned = batchStats.FilesScanned;
        var filesModified = batchStats.FilesModified;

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
