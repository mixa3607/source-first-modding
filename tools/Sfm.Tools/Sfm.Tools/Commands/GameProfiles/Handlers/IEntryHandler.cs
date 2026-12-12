using Sfm.Tools.Commands.GameProfiles.Profile;
using Sfm.Tools.Commands.GameProfiles.Profile.Manifest;

namespace Sfm.Tools.Commands.GameProfiles.Handlers;

internal interface IEntryHandler
{
    bool IsApplicable(string virtualPath);

    bool SupportsOperation(OperationMode mode);

    bool RequiresLayerRoot(OperationMode mode);

    void ValidateOperation(string layerName, Operation operation);

    DesiredEntry MergeDesired(
        DesiredEntry? existing,
        string virtualPath,
        string targetFsPath,
        Layer layer,
        Operation operation,
        string? sourceFsPath);

    IReadOnlyDictionary<string, ActualEntry> ReadActual(
        IReadOnlyDictionary<string, string> files,
        IReadOnlySet<string> desiredPaths);

    IReadOnlyList<PlannedChange> BuildPlan(
        IReadOnlyDictionary<string, ActualEntry> actual,
        IReadOnlyDictionary<string, DesiredEntry> desired);

    void Apply(PlannedChange change);
}

internal abstract record DesiredEntry(
    IEntryHandler Handler,
    string VirtualPath,
    string TargetFsPath,
    Layer Layer,
    Operation Operation);

internal abstract record ActualEntry(
    IEntryHandler Handler,
    string VirtualPath,
    string FsPath);

internal abstract record PlannedChange(
    IEntryHandler Handler,
    string TargetFsPath,
    Layer Layer,
    Operation Operation);
