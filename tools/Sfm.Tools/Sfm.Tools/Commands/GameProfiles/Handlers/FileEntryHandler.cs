using Microsoft.Extensions.Logging;
using Sfm.Tools.Commands.GameProfiles.Profile;
using Sfm.Tools.Commands.GameProfiles.Profile.Manifest;

namespace Sfm.Tools.Commands.GameProfiles.Handlers;

internal sealed class FileEntryHandler(ILogger<FileEntryHandler> logger) : IEntryHandler
{
    private const long MaxModifiedDriftTicks = 1; // 100 ns (single NTFS tick)

    private readonly ILogger<FileEntryHandler> _logger = logger;

    public bool IsApplicable(string virtualPath) => true;

    public bool SupportsOperation(OperationMode mode) => mode == OperationMode.Copy;

    public bool RequiresLayerRoot(OperationMode mode) => mode == OperationMode.Copy;

    public void ValidateOperation(string layerName, Operation operation)
    {
        if (operation.BepInExConfigSet is not null)
        {
            throw new ArgumentException(
                $"Layer '{layerName}' operation {operation.Mode} cannot specify 'bepinexConfigSet'.");
        }
    }

    public DesiredEntry MergeDesired(
        DesiredEntry? existing,
        string virtualPath,
        string targetFsPath,
        Layer layer,
        Operation operation,
        string? sourceFsPath)
    {
        if (operation.Mode != OperationMode.Copy)
        {
            throw new IOException(
                $"Operation {operation.Mode} in layer '{layer.Name}' is not supported for '/{virtualPath}'.");
        }

        return new Desired(this, virtualPath, targetFsPath, layer, operation, sourceFsPath!);
    }

    public IReadOnlyDictionary<string, ActualEntry> ReadActual(
        IReadOnlyDictionary<string, string> files,
        IReadOnlySet<string> desiredPaths)
    {
        var result = new Dictionary<string, ActualEntry>(files.Count, StringComparer.Ordinal);
        foreach (var (virtualPath, fsPath) in files)
        {
            FileStamp? stamp = desiredPaths.Contains(virtualPath) ? ReadStamp(fsPath) : null;
            result[virtualPath] = new Actual(this, virtualPath, fsPath, stamp);
        }

        return result;
    }

    public IReadOnlyList<PlannedChange> BuildPlan(
        IReadOnlyDictionary<string, ActualEntry> actual,
        IReadOnlyDictionary<string, DesiredEntry> desired)
    {
        var changes = new List<PlannedChange>();
        foreach (var entry in desired.Values.Cast<Desired>())
        {
            var actualStamp = actual.TryGetValue(entry.VirtualPath, out var found)
                ? ((Actual)found).Stamp
                : null;
            var sourceStamp = ReadStamp(entry.SourceFsPath);

            if (actualStamp is not null && Matches(actualStamp.Value, sourceStamp))
                continue;

            changes.Add(new PlanItem(this, entry.TargetFsPath, entry.Layer, entry.Operation, entry.SourceFsPath));
        }

        return changes;
    }

    public void Apply(PlannedChange change)
    {
        var item = (PlanItem)change;
        Directory.CreateDirectory(Path.GetDirectoryName(item.TargetFsPath)!);
        // Unlink before copying so an externally hardlinked target is never modified in place.
        File.Delete(item.TargetFsPath);

        _logger.LogDebug("Copy {Path}", item.TargetFsPath);
        File.Copy(item.SourceFsPath, item.TargetFsPath);
    }

    private static FileStamp ReadStamp(string path)
    {
        var info = new FileInfo(path);
        return new FileStamp(info.Length, info.LastWriteTimeUtc.Ticks);
    }

    private static bool Matches(FileStamp actual, FileStamp source) =>
        actual.Size == source.Size &&
        Math.Abs(actual.ModifiedUtcTicks - source.ModifiedUtcTicks) <= MaxModifiedDriftTicks;

    private readonly record struct FileStamp(long Size, long ModifiedUtcTicks);

    private sealed record Desired(
        IEntryHandler Handler,
        string VirtualPath,
        string TargetFsPath,
        Layer Layer,
        Operation Operation,
        string SourceFsPath)
        : DesiredEntry(Handler, VirtualPath, TargetFsPath, Layer, Operation);

    private sealed record Actual(
        IEntryHandler Handler,
        string VirtualPath,
        string FsPath,
        FileStamp? Stamp)
        : ActualEntry(Handler, VirtualPath, FsPath);

    private sealed record PlanItem(
        IEntryHandler Handler,
        string TargetFsPath,
        Layer Layer,
        Operation Operation,
        string SourceFsPath)
        : PlannedChange(Handler, TargetFsPath, Layer, Operation);
}
