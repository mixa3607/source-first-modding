using System.Text.Json.Serialization;
using JetBrains.Annotations;

namespace Sfm.Tools.Services.Polish.Analysis;

[UsedImplicitly(ImplicitUseTargetFlags.WithMembers)]
public sealed record SymbolCandidate(
    string Type,
    string Method,
    string[] ParameterTypes,
    string Kind,
    string Name,
    string SymbolType,
    int Line,
    bool IsUninformative,
    bool RenameAllowed,
    string? DisallowReason);

[UsedImplicitly(ImplicitUseTargetFlags.WithMembers)]
public sealed record NeighborTypeInfo(
    string FullType,
    string RelativePath,
    string AbsolutePath);

[UsedImplicitly(ImplicitUseTargetFlags.WithMembers)]
public sealed record IncomingNeighborInfo(
    string FullType,
    string RelativePath,
    string AbsolutePath,
    int ReferenceCount);

[UsedImplicitly(ImplicitUseTargetFlags.WithMembers)]
public sealed record MemberSummaryTarget(
    string Target,
    string Type,
    string Name,
    string[]? ParameterTypes,
    int Line,
    bool HasDocComment);

[UsedImplicitly(ImplicitUseTargetFlags.WithMembers)]
public sealed class InspectResult
{
    [JsonPropertyName("targetFile")]
    public string TargetFile { get; set; } = "";

    [JsonPropertyName("relativePath")]
    public string RelativePath { get; set; } = "";

    [JsonPropertyName("types")]
    public List<string> Types { get; set; } = [];

    [JsonPropertyName("uninformativeCount")]
    public int UninformativeCount { get; set; }

    [JsonPropertyName("symbols")]
    public List<SymbolCandidate> Symbols { get; set; } = [];

    [JsonPropertyName("commentTargets")]
    public List<MemberSummaryTarget> CommentTargets { get; set; } = [];

    [JsonPropertyName("neighbors")]
    public List<NeighborTypeInfo> Neighbors { get; set; } = [];

    [JsonPropertyName("incomingNeighbors")]
    public List<IncomingNeighborInfo> IncomingNeighbors { get; set; } = [];
}

[UsedImplicitly(ImplicitUseTargetFlags.WithMembers)]
public sealed record ScanFileEntry(
    string RelativePath,
    string AbsolutePath,
    string PrimaryType,
    bool IsOverride,
    int LineCount,
    int UninformativeLocals,
    int UninformativeParameters,
    int TotalUninformative,
    Dictionary<string, int> SampleCounts);

[UsedImplicitly(ImplicitUseTargetFlags.WithMembers)]
public sealed class ScanResult
{
    [JsonPropertyName("totalFiles")]
    public int TotalFiles { get; set; }

    [JsonPropertyName("overrideFiles")]
    public int OverrideFiles { get; set; }

    [JsonPropertyName("filesWithUninformative")]
    public int FilesWithUninformative { get; set; }

    [JsonPropertyName("entries")]
    public List<ScanFileEntry> Entries { get; set; } = [];
}
