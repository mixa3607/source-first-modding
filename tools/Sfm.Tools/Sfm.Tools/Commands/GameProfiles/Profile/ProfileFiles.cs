using Microsoft.Extensions.Logging;
using Sfm.Tools.Commands.GameProfiles.Handlers;
using Sfm.Tools.Commands.GameProfiles.Profile.Manifest;

namespace Sfm.Tools.Commands.GameProfiles.Profile;

internal sealed class ProfileFiles(
    IEnumerable<IEntryHandler> handlers,
    ILogger<ProfileFiles> logger)
{
    private readonly IEntryHandler[] _handlers = handlers.ToArray();
    private readonly ILogger<ProfileFiles> _logger = logger;

    public void CheckProfile(string repo, string profile)
    {
        if (!ProfilePaths.Within(profile, repo) ||
            ProfilePaths.Within(profile, Path.Combine(repo, "original", "files")))
        {
            throw new IOException($"Profile must be inside the repository, outside original/files: {profile}");
        }

        ProfilePaths.CheckDirectories(profile);
    }

    public ProfilePrepareDiff Prepare(string repo, Profile profile, string output)
    {
        _logger.LogInformation("Stage: plan desired tree");
        var (desiredEntries, desiredDirs) = BuildDesiredTree(repo, profile, output);

        _logger.LogInformation("Stage: check output");
        CheckOutputParents(output, desiredEntries);

        _logger.LogInformation("Stage: scan existing files");
        var actualFiles = new Dictionary<string, string>(StringComparer.Ordinal);
        var actualDirs = new HashSet<string>(StringComparer.Ordinal);
        if (Directory.Exists(output))
        {
            ScanDirectory(new DirectoryInfo(output), string.Empty, actualFiles, actualDirs);
        }

        var emptyDirsToDelete = CheckOutputConflicts(desiredEntries, desiredDirs, actualFiles, actualDirs);

        _logger.LogInformation("Stage: diff trees");
        var desiredPathSet = desiredEntries.Keys.ToHashSet(StringComparer.Ordinal);
        var actualByHandler = actualFiles
            .GroupBy(pair => PickHandler(pair.Key))
            .ToDictionary(
                group => group.Key,
                group => group.Key.ReadActual(
                    group.ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.Ordinal),
                    desiredPathSet));

        var changes = new List<PlannedChange>();
        foreach (var group in desiredEntries.GroupBy(pair => pair.Value.Handler))
        {
            var actualForHandler = actualByHandler.TryGetValue(group.Key, out var entries)
                ? entries
                : new Dictionary<string, ActualEntry>();
            var desiredForHandler = group.ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.Ordinal);
            changes.AddRange(group.Key.BuildPlan(actualForHandler, desiredForHandler));
        }

        var copied = changes.Count(c => c.Operation.Mode == OperationMode.Copy);
        var hardlinked = changes.Count(c => c.Operation.Mode == OperationMode.Hardlink);
        var patched = changes.Count(c => c.Operation.Mode == OperationMode.BepInExConfigSet);
        var unchanged = desiredEntries.Count - changes.Count;

        _logger.LogInformation(
            "Diff: unchanged files={Unchanged}, copy={Copied}, hardlink={Hardlinked}, patched configs={Patched}",
            unchanged, copied, hardlinked, patched);

        _logger.LogInformation("Stage: apply plan");
        ApplyPlan(emptyDirsToDelete, changes);

        _logger.LogInformation("Stage: report extra files");
        var extraFiles = actualFiles.Keys.Where(path => !desiredEntries.ContainsKey(path)).ToArray();
        _logger.LogInformation("Extra files: {Count}", extraFiles.Length);
        foreach (var path in extraFiles)
        {
            _logger.LogDebug("Extra file: {Path}", path);
        }

        return new ProfilePrepareDiff(unchanged, copied, hardlinked, patched, extraFiles.Length);
    }

    private IEntryHandler PickHandler(string virtualPath) =>
        _handlers.First(handler => handler.IsApplicable(virtualPath));

    private (Dictionary<string, DesiredEntry> Entries, HashSet<string> Directories) BuildDesiredTree(
        string repo,
        Profile profile,
        string output)
    {
        var entries = new Dictionary<string, DesiredEntry>(StringComparer.Ordinal);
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
                : ProfilePaths.ResolvePath(repo, layer.Root);

            foreach (var operation in layer.Operations)
            {
                _logger.LogInformation("Operation: {Mode} {Path}", operation.Mode, operation.Path);
                foreach (var (virtualPath, sourceFsPath) in ExpandOperation(layerRoot, output, operation))
                {
                    var handler = PickHandler(virtualPath);
                    if (entries.TryGetValue(virtualPath, out var existing) && existing.Handler != handler)
                    {
                        throw new IOException(
                            $"Conflicting handlers for '/{virtualPath}': {existing.Operation.Mode} vs {operation.Mode}");
                    }

                    var targetFsPath = ProfilePaths.ResolvePath(output, virtualPath);
                    entries[virtualPath] = handler.MergeDesired(
                        existing, virtualPath, targetFsPath, layer, operation, sourceFsPath);
                }
            }
        }

        var directories = new HashSet<string>(StringComparer.Ordinal);
        foreach (var virtualPath in entries.Keys)
        {
            for (var parent = ProfilePaths.GetParentVirtualPath(virtualPath);
                 parent.Length > 0;
                 parent = ProfilePaths.GetParentVirtualPath(parent))
            {
                if (entries.ContainsKey(parent))
                {
                    throw new IOException($"Layers disagree on file/directory type: /{parent}");
                }

                directories.Add(parent);
            }
        }

        return (entries, directories);
    }

    private static IEnumerable<(string VirtualPath, string? SourceFsPath)> ExpandOperation(
        string? layerRoot,
        string output,
        Operation operation)
    {
        if (operation.Mode is OperationMode.Copy or OperationMode.Hardlink)
        {
            var source = ProfilePaths.ResolvePath(layerRoot!, operation.Path);
            ProfilePaths.CheckDirectories(Path.GetDirectoryName(source)!);
            var virtualBase = ProfilePaths.NormalizeVirtualPath(operation.Path);
            return EnumerateSourceFiles(source, virtualBase, output);
        }

        return [(ProfilePaths.NormalizeVirtualPath(operation.Path), null),];
    }

    private static IEnumerable<(string VirtualPath, string? SourceFsPath)> EnumerateSourceFiles(
        string source,
        string virtualPath,
        string output)
    {
        if (ProfilePaths.Within(source, output) || ProfilePaths.Within(output, source))
        {
            throw new IOException($"Source overlaps output: {source}");
        }

        var attributes = File.GetAttributes(source);
        if (attributes.HasFlag(FileAttributes.ReparsePoint))
        {
            throw new IOException($"Linked source is not supported: {source}");
        }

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

    private static void CheckOutputParents(string output, Dictionary<string, DesiredEntry> desiredEntries)
    {
        ProfilePaths.CheckDirectories(output);
        foreach (var entry in desiredEntries.Values)
        {
            ProfilePaths.CheckDirectories(Path.GetDirectoryName(entry.TargetFsPath)!);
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
        Dictionary<string, DesiredEntry> desiredEntries,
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
        foreach (var (virtualPath, desired) in desiredEntries)
        {
            if (actualFiles.TryGetValue(virtualPath, out var existingFile) &&
                File.GetAttributes(existingFile).HasFlag(FileAttributes.ReparsePoint))
            {
                throw new IOException($"Linked output file is not supported: {existingFile}");
            }

            if (actualDirs.Contains(virtualPath))
            {
                var dirPrefix = virtualPath + "/";
                if (actualFiles.Keys.Any(path => path.StartsWith(dirPrefix, StringComparison.Ordinal)))
                {
                    throw new IOException(
                        $"Target path conflicts with non-empty existing directory: {desired.TargetFsPath}");
                }

                emptyDirsToDelete.Add(desired.TargetFsPath);
            }
        }

        return emptyDirsToDelete;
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
                change.Handler.Apply(change);
            }
        }
    }
}
