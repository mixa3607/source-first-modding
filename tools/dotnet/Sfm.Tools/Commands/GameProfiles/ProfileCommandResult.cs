using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using JetBrains.Annotations;
using Sfm.Tools.Services.GameProfiles;

namespace Sfm.Tools.Commands.GameProfiles;

[UsedImplicitly(ImplicitUseTargetFlags.WithMembers)]
public sealed record ProfileCommandResult(
    ProfileCommandStatus Status,
    int? Pid,
    string RunDir,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] ProfilePrepareDiff? Diff = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] JsonNode? Runtime = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] IReadOnlyList<string>? ExeArgs = null);

[UsedImplicitly(ImplicitUseTargetFlags.WithMembers)]
public sealed record ProfileScreenshotResult(
    string Path,
    int Width,
    int Height,
    int ByteLength);

[UsedImplicitly(ImplicitUseTargetFlags.WithMembers)]
public sealed record ProfileExecCompileErrorResult(
    bool Ok,
    IReadOnlyList<string> Diagnostics);
