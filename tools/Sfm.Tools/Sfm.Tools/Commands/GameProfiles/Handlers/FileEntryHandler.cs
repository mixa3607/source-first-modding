using CliWrap;
using Microsoft.Extensions.Logging;
using Sfm.Tools.Commands.GameProfiles.Profile;
using Sfm.Tools.Commands.GameProfiles.Profile.Manifest;

namespace Sfm.Tools.Commands.GameProfiles.Handlers;

internal sealed class FileEntryHandler(
    FileMetadataReader metadataReader,
    ILogger<FileEntryHandler> logger) : IEntryHandler
{
    private readonly FileMetadataReader _metadataReader = metadataReader;
    private readonly ILogger<FileEntryHandler> _logger = logger;

    public bool IsApplicable(string virtualPath) => true;

    public DesiredEntry MergeDesired(
        DesiredEntry? existing,
        string virtualPath,
        string targetFsPath,
        Layer layer,
        Operation operation,
        string? sourceFsPath)
    {
        if (operation.Mode is not (OperationMode.Copy or OperationMode.Hardlink))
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
        var metadata = _metadataReader.Read(files
            .Where(pair => desiredPaths.Contains(pair.Key))
            .Select(pair => pair.Value));

        var result = new Dictionary<string, ActualEntry>(files.Count, StringComparer.Ordinal);
        foreach (var (virtualPath, fsPath) in files)
        {
            metadata.TryGetValue(fsPath, out var meta);
            result[virtualPath] = new Actual(this, virtualPath, fsPath, meta);
        }

        return result;
    }

    public IReadOnlyList<PlannedChange> BuildPlan(
        IReadOnlyDictionary<string, ActualEntry> actual,
        IReadOnlyDictionary<string, DesiredEntry> desired)
    {
        var desiredFiles = desired.Values.Cast<Desired>().ToArray();
        var sourceMetadata = _metadataReader.Read(desiredFiles.Select(entry => entry.SourceFsPath));
        var changes = new List<PlannedChange>();

        foreach (var entry in desiredFiles)
        {
            var actualMeta = actual.TryGetValue(entry.VirtualPath, out var found)
                ? ((Actual)found).Metadata
                : null;
            var sourceMeta = sourceMetadata[entry.SourceFsPath];

            if (actualMeta is not null && Matches(actualMeta, sourceMeta, entry.Operation.Mode))
            {
                continue;
            }

            changes.Add(new PlanItem(this, entry.TargetFsPath, entry.Layer, entry.Operation, entry.SourceFsPath));
        }

        return changes;
    }

    public void Apply(PlannedChange change)
    {
        var item = (PlanItem)change;
        Directory.CreateDirectory(Path.GetDirectoryName(item.TargetFsPath)!);
        // Never overwrite a hardlink: unlink its name before writing a replacement.
        File.Delete(item.TargetFsPath);

        if (item.Operation.Mode == OperationMode.Copy)
        {
            _logger.LogDebug("Copy {Path}", item.TargetFsPath);
            File.Copy(item.SourceFsPath, item.TargetFsPath);
            return;
        }

        _logger.LogDebug("Link {Path}", item.TargetFsPath);
        Cli.Wrap("ln")
            .WithArguments(["--", item.SourceFsPath, item.TargetFsPath,])
            .WithStandardErrorPipe(PipeTarget.ToStream(Console.OpenStandardError()))
            .ExecuteAsync()
            .Task.GetAwaiter().GetResult();
    }

    private const long MaxModifiedDriftNanoseconds = 100;

    private static bool Matches(FileMetadata actual, FileMetadata source, OperationMode mode) =>
        mode == OperationMode.Hardlink
            ? actual.Identity == source.Identity
            : actual.Links == 1
              && actual.Size == source.Size
              && Math.Abs(actual.ModifiedUnixNanoseconds - source.ModifiedUnixNanoseconds) <= MaxModifiedDriftNanoseconds;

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
        FileMetadata? Metadata)
        : ActualEntry(Handler, VirtualPath, FsPath);

    private sealed record PlanItem(
        IEntryHandler Handler,
        string TargetFsPath,
        Layer Layer,
        Operation Operation,
        string SourceFsPath)
        : PlannedChange(Handler, TargetFsPath, Layer, Operation);
}
