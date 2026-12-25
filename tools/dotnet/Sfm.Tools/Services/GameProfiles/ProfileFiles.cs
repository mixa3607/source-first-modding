using Microsoft.Extensions.Logging;
using Sfm.Common.Services;
using Sfm.Tools.Services.GameProfiles.Handlers;
using Sfm.Tools.Services.GameProfiles.Manifest;

namespace Sfm.Tools.Services.GameProfiles;

internal sealed class ProfileFiles(ILogger<ProfileFiles> logger)
{
    private const long MaxModifiedDriftTicks = 1; // 100 ns (single NTFS tick)

    private readonly ILogger<ProfileFiles> _logger = logger;

    public void CheckProfile(string repo, string profile)
    {
        if (!ProfilePaths.Within(profile, repo) ||
            ProfilePaths.Within(profile, Path.Combine(repo, "original", "files")))
        {
            throw new IOException($"Profile must be inside the repository, outside original/files: {profile}");
        }
    }

    public ProfilePrepareDiff Prepare(
        string repo,
        Profile profile,
        string output,
        string? unityProjectLocalDir = null)
    {
        _logger.LogInformation("Stage: plan desired tree");
        var (desiredCopies, desiredConfigs, desiredDirs) = BuildDesiredTree(repo, profile, output, unityProjectLocalDir);

        _logger.LogInformation("Stage: scan existing files");
        var actualFiles = new Dictionary<string, string>(StringComparer.Ordinal);
        var actualDirs = new HashSet<string>(StringComparer.Ordinal);
        if (Directory.Exists(output))
        {
            ScanDirectory(new DirectoryInfo(output), string.Empty, actualFiles, actualDirs);
        }

        var emptyDirsToDelete = CheckOutputConflicts(desiredCopies, desiredConfigs, desiredDirs, actualFiles, actualDirs);

        _logger.LogInformation("Stage: diff trees");
        var changes = BuildPlan(desiredCopies, desiredConfigs, actualFiles);

        var copied = changes.Count(c => c.Operation.Mode == OperationMode.Copy);
        var patched = changes.Count(c => c.Operation.Mode == OperationMode.BepInExConfigSet);
        var unchanged = desiredCopies.Count + desiredConfigs.Count - changes.Count;

        _logger.LogInformation(
            "Diff: unchanged files={Unchanged}, copy={Copied}, patched configs={Patched}",
            unchanged, copied, patched);

        _logger.LogInformation("Stage: apply plan");
        ApplyPlan(emptyDirsToDelete, changes);

        _logger.LogInformation("Stage: report extra files");
        var extraFiles = actualFiles.Keys
            .Where(path => !desiredCopies.ContainsKey(path) && !desiredConfigs.ContainsKey(path))
            .ToArray();
        _logger.LogInformation("Extra files: {Count}", extraFiles.Length);
        foreach (var path in extraFiles)
        {
            _logger.LogDebug("Extra file: {Path}", path);
        }

        return new ProfilePrepareDiff(unchanged, copied, patched, extraFiles.Length);
    }

    private (
        Dictionary<string, DesiredCopy> Copies,
        Dictionary<string, DesiredConfig> Configs,
        HashSet<string> Directories) BuildDesiredTree(
        string repo,
        Profile profile,
        string output,
        string? unityProjectLocalDir)
    {
        var copies = new Dictionary<string, DesiredCopy>(StringComparer.Ordinal);
        var configs = new Dictionary<string, DesiredConfig>(StringComparer.Ordinal);

        foreach (var layer in profile.Layers)
        {
            if (layer.Disabled)
            {
                _logger.LogInformation("Layer: {Layer} (disabled)", layer.Name);
                continue;
            }

            _logger.LogInformation("Layer: {Layer}; root: {Root}", layer.Name, layer.Root ?? "<none>");
            var layerRoot = string.IsNullOrWhiteSpace(layer.Root)
                ? null
                : ResolveLayerRoot(repo, layer.Root, unityProjectLocalDir);

            foreach (var operation in layer.Operations)
            {
                _logger.LogInformation("Operation: {Mode} {Path}", operation.Mode, operation.Path);
                if (operation.Mode == OperationMode.Copy)
                {
                    var source = ProfilePaths.ResolvePath(layerRoot!, operation.Path);
                    var virtualBase = ProfilePaths.NormalizeVirtualPath(operation.Path);
                    foreach (var (virtualPath, sourceFsPath) in EnumerateSourceFiles(source, virtualBase, output))
                    {
                        if (IsBepInExConfigFile(virtualPath))
                        {
                            throw new IOException(
                                $"Operation {operation.Mode} in layer '{layer.Name}' cannot target BepInEx .cfg file: /{virtualPath}");
                        }

                        var targetFsPath = ProfilePaths.ResolvePath(output, virtualPath);
                        copies[virtualPath] = new DesiredCopy(virtualPath, targetFsPath, layer, operation, sourceFsPath);
                    }
                }
                else
                {
                    var virtualPath = ProfilePaths.NormalizeVirtualPath(operation.Path);
                    if (!IsCanonicalBepInExConfigFile(virtualPath))
                    {
                        throw new IOException(
                            $"bepinexConfigSet path in layer '{layer.Name}' must be a .cfg file under /BepInEx/config/: /{virtualPath}");
                    }

                    var targetFsPath = ProfilePaths.ResolvePath(output, virtualPath);
                    MergeDesiredConfig(configs, virtualPath, targetFsPath, layer, operation);
                }
            }
        }

        var directories = new HashSet<string>(StringComparer.Ordinal);
        foreach (var virtualPath in copies.Keys.Concat(configs.Keys))
        {
            for (var parent = ProfilePaths.GetParentVirtualPath(virtualPath);
                 parent.Length > 0;
                 parent = ProfilePaths.GetParentVirtualPath(parent))
            {
                if (copies.ContainsKey(parent) || configs.ContainsKey(parent))
                {
                    throw new IOException($"Layers disagree on file/directory type: /{parent}");
                }

                directories.Add(parent);
            }
        }

        return (copies, configs, directories);
    }

    private static string ResolveLayerRoot(string repo, string rawRoot, string? unityProjectLocalDir)
    {
        const string unityProjectToken = "$unityProject";
        if (rawRoot.Equals(unityProjectToken, StringComparison.Ordinal) ||
            rawRoot.StartsWith(unityProjectToken + "/", StringComparison.Ordinal))
        {
            if (string.IsNullOrWhiteSpace(unityProjectLocalDir))
            {
                throw new IOException(
                    $"Layer root '{rawRoot}' requires 'unityProject.localDir' to be configured in game.local.yaml.");
            }

            var subPath = rawRoot.Length == unityProjectToken.Length
                ? "/"
                : rawRoot[unityProjectToken.Length..];
            return ProfilePaths.ResolvePath(unityProjectLocalDir, subPath);
        }

        return ProfilePaths.ResolvePath(repo, rawRoot);
    }

    private static void MergeDesiredConfig(
        Dictionary<string, DesiredConfig> configs,
        string virtualPath,
        string targetFsPath,
        Layer layer,
        Operation operation)
    {
        var desired = configs.TryGetValue(virtualPath, out var existing)
            ? existing with { Layer = layer, Operation = operation, }
            : new DesiredConfig(virtualPath, targetFsPath, layer, operation,
                new Dictionary<BepInExConfigKey, string>(), []);

        foreach (var (section, entries) in operation.BepInExConfigSet!)
        {
            foreach (var (key, value) in entries)
            {
                var configKey = new BepInExConfigKey(section, key);
                if (desired.SettingsMap.ContainsKey(configKey))
                {
                    var index = desired.OrderedSettings.FindIndex(pair => pair.Key == configKey);
                    desired.OrderedSettings[index] = new KeyValuePair<BepInExConfigKey, string>(configKey, value);
                }
                else
                {
                    desired.OrderedSettings.Add(new KeyValuePair<BepInExConfigKey, string>(configKey, value));
                }

                desired.SettingsMap[configKey] = value;
            }
        }

        configs[virtualPath] = desired;
    }

    private static IEnumerable<(string VirtualPath, string SourceFsPath)> EnumerateSourceFiles(
        string source,
        string virtualPath,
        string output)
    {
        if (PathSafety.PathsOverlap(source, output))
        {
            throw new IOException($"Source overlaps output: {source}");
        }

        var attributes = File.GetAttributes(source);
        if (!attributes.HasFlag(FileAttributes.Directory))
        {
            yield return (virtualPath, source);
            yield break;
        }

        foreach (var child in Directory.EnumerateFileSystemEntries(source))
        {
            var childVirtual = ProfilePaths.CombineVirtual(virtualPath, Path.GetFileName(child));
            foreach (var item in EnumerateSourceFiles(child, childVirtual, output))
            {
                yield return item;
            }
        }
    }

    private static void ScanDirectory(
        DirectoryInfo directory,
        string virtualPrefix,
        Dictionary<string, string> actualFiles,
        HashSet<string> actualDirs)
    {
        if (directory.Attributes.HasFlag(FileAttributes.ReparsePoint))
        {
            throw new IOException($"Output directory is a symbolic link: {directory.FullName}");
        }

        foreach (var item in directory.EnumerateFileSystemInfos())
        {
            var childVirtual = ProfilePaths.CombineVirtual(virtualPrefix, item.Name);
            if (item.Attributes.HasFlag(FileAttributes.Directory))
            {
                if (item.Attributes.HasFlag(FileAttributes.ReparsePoint))
                {
                    throw new IOException($"Output directory is a symbolic link: {item.FullName}");
                }

                actualDirs.Add(childVirtual);
                ScanDirectory((DirectoryInfo)item, childVirtual, actualFiles, actualDirs);
            }
            else
            {
                actualFiles[childVirtual] = item.FullName;
            }
        }
    }

    private static List<string> CheckOutputConflicts(
        Dictionary<string, DesiredCopy> desiredCopies,
        Dictionary<string, DesiredConfig> desiredConfigs,
        HashSet<string> desiredDirs,
        Dictionary<string, string> actualFiles,
        HashSet<string> actualDirs)
    {
        foreach (var desiredDir in desiredDirs)
        {
            if (actualFiles.TryGetValue(desiredDir, out var blockingFile))
            {
                throw new IOException($"Output file/directory conflict: {blockingFile}");
            }
        }

        var emptyDirsToDelete = new List<string>();
        var desiredTargets = desiredCopies.Values
            .Select(c => (c.VirtualPath, c.TargetFsPath))
            .Concat(desiredConfigs.Values.Select(c => (c.VirtualPath, c.TargetFsPath)));

        foreach (var (virtualPath, targetFsPath) in desiredTargets)
        {
            if (!actualDirs.Contains(virtualPath))
            {
                continue;
            }

            var dirPrefix = virtualPath + "/";
            if (actualFiles.Keys.Any(path => path.StartsWith(dirPrefix, StringComparison.Ordinal)))
            {
                throw new IOException(
                    $"Target path conflicts with non-empty existing directory: {targetFsPath}");
            }

            emptyDirsToDelete.Add(targetFsPath);
        }

        return emptyDirsToDelete;
    }

    private static List<PlannedChange> BuildPlan(
        Dictionary<string, DesiredCopy> desiredCopies,
        Dictionary<string, DesiredConfig> desiredConfigs,
        Dictionary<string, string> actualFiles)
    {
        var changes = new List<PlannedChange>();

        foreach (var entry in desiredCopies.Values)
        {
            var sourceStamp = ReadStamp(entry.SourceFsPath);
            if (actualFiles.TryGetValue(entry.VirtualPath, out var existingPath) &&
                Matches(ReadStamp(existingPath), sourceStamp))
            {
                continue;
            }

            changes.Add(new PlannedChange(entry.TargetFsPath, entry.Layer, entry.Operation,
                SourceFsPath: entry.SourceFsPath, ConfigContent: null));
        }

        foreach (var entry in desiredConfigs.Values)
        {
            if (!actualFiles.TryGetValue(entry.VirtualPath, out var existingPath))
            {
                var content = BepInExConfigDocument.Empty().Apply(entry.OrderedSettings);
                changes.Add(new PlannedChange(entry.TargetFsPath, entry.Layer, entry.Operation,
                    SourceFsPath: null, ConfigContent: content));
                continue;
            }

            var doc = BepInExConfigDocument.Parse(File.ReadAllText(existingPath, FileOps.Utf8NoBom));
            if (!doc.HasChanges(entry.SettingsMap))
            {
                continue;
            }

            changes.Add(new PlannedChange(entry.TargetFsPath, entry.Layer, entry.Operation,
                SourceFsPath: null, ConfigContent: doc.Apply(entry.OrderedSettings)));
        }

        return changes;
    }

    private void ApplyPlan(List<string> emptyDirsToDelete, List<PlannedChange> changes)
    {
        foreach (var dir in emptyDirsToDelete)
        {
            _logger.LogDebug("Remove empty directory {Dir}", dir);
            Directory.Delete(dir, recursive: true);
        }

        foreach (var group in changes.GroupBy(c => (c.Layer, c.Operation)))
        {
            var (layer, op) = group.Key;
            _logger.LogInformation("Applying layer: {Layer}; operation: {Mode} {Path}",
                layer.Name, op.Mode, op.Path);
            foreach (var change in group)
            {
                Directory.CreateDirectory(Path.GetDirectoryName(change.TargetFsPath)!);
                // Unlink before writing so an externally hardlinked or symlinked target is never modified in place.
                File.Delete(change.TargetFsPath);

                if (change.SourceFsPath is not null)
                {
                    _logger.LogDebug("Copy {Path}", change.TargetFsPath);
                    File.Copy(change.SourceFsPath, change.TargetFsPath);
                }
                else
                {
                    _logger.LogDebug("Write BepInEx config {Path}", change.TargetFsPath);
                    File.WriteAllText(change.TargetFsPath, change.ConfigContent!, FileOps.Utf8NoBom);
                }
            }
        }
    }

    private static bool IsBepInExConfigFile(string virtualPath) =>
        virtualPath.StartsWith("BepInEx/config/", StringComparison.OrdinalIgnoreCase) &&
        virtualPath.EndsWith(".cfg", StringComparison.OrdinalIgnoreCase);

    private static bool IsCanonicalBepInExConfigFile(string virtualPath) =>
        virtualPath.StartsWith("BepInEx/config/", StringComparison.Ordinal) &&
        virtualPath.EndsWith(".cfg", StringComparison.Ordinal) &&
        Path.GetFileName(virtualPath).Length > ".cfg".Length;

    private static FileStamp ReadStamp(string path)
    {
        var info = new FileInfo(path);
        return new FileStamp(info.Length, info.LastWriteTimeUtc.Ticks);
    }

    private static bool Matches(FileStamp actual, FileStamp source) =>
        actual.Size == source.Size &&
        Math.Abs(actual.ModifiedUtcTicks - source.ModifiedUtcTicks) <= MaxModifiedDriftTicks;

    private readonly record struct FileStamp(long Size, long ModifiedUtcTicks);

    private sealed record DesiredCopy(
        string VirtualPath,
        string TargetFsPath,
        Layer Layer,
        Operation Operation,
        string SourceFsPath);

    private sealed record DesiredConfig(
        string VirtualPath,
        string TargetFsPath,
        Layer Layer,
        Operation Operation,
        Dictionary<BepInExConfigKey, string> SettingsMap,
        List<KeyValuePair<BepInExConfigKey, string>> OrderedSettings);

    private sealed record PlannedChange(
        string TargetFsPath,
        Layer Layer,
        Operation Operation,
        string? SourceFsPath,
        string? ConfigContent);
}
