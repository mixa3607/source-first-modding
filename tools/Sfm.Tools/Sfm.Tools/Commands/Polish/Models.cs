using System.Diagnostics.CodeAnalysis;
using System.Text.Json.Serialization;

namespace Sfm.Tools.Commands.Polish;

internal sealed class PolishPlan
{
    [JsonPropertyName("renames")]
    [AllowNull]
    public List<RenameEntry> Renames { get; set => field = value ?? []; } = [];

    [JsonPropertyName("comments")]
    [AllowNull]
    public List<CommentEntry> Comments { get; set => field = value ?? []; } = [];
}

internal sealed class RenameEntry
{
    [JsonPropertyName("type")]
    public string? Type { get; set; }

    [JsonPropertyName("method")]
    public string? Method { get; set; }

    [JsonPropertyName("parameterTypes")]
    public List<string>? ParameterTypes { get; set; }

    [JsonPropertyName("kind")]
    public string? Kind { get; set; }

    [JsonPropertyName("old")]
    public string Old { get; set; } = "";

    [JsonPropertyName("new")]
    public string New { get; set; } = "";

    [JsonPropertyName("line")]
    public int? Line { get; set; }
}

internal sealed class CommentEntry
{
    [JsonPropertyName("target")]
    public string Target { get; set; } = "";

    [JsonPropertyName("type")]
    public string? Type { get; set; }

    [JsonPropertyName("name")]
    public string? Name { get; set; }

    [JsonPropertyName("method")]
    public string? Method { get; set; }

    [JsonPropertyName("parameterTypes")]
    public List<string>? ParameterTypes { get; set; }

    [JsonPropertyName("summary")]
    public string Summary { get; set; } = "";
}

// ReSharper disable NotAccessedPositionalProperty.Global
internal sealed record AppliedRenameInfo(
    string ContainingTypeFullName,
    string MethodName,
    string[] ParameterTypes,
    string Kind,
    string OldName,
    string NewName,
    int DeclarationLine,
    int TokenCount,
    int? ParameterOrdinal);

internal sealed record IlDiffEntry(
    string TypeName,
    string? MemberName,
    string Category,
    int? InstructionIndex,
    string Before,
    string After);

internal sealed class ApplyResult
{
    [JsonPropertyName("passed")]
    public bool Passed { get; set; }

    [JsonPropertyName("targetFile")]
    public string TargetFile { get; set; } = "";

    [JsonPropertyName("outputFile")]
    public string? OutputFile { get; set; }

    [JsonPropertyName("appliedRenames")]
    public List<AppliedRenameInfo> AppliedRenames { get; set; } = [];

    [JsonPropertyName("appliedComments")]
    public int AppliedComments { get; set; }

    [JsonPropertyName("validationErrors")]
    public List<string> ValidationErrors { get; set; } = [];

    [JsonPropertyName("compileErrors")]
    public List<string> CompileErrors { get; set; } = [];

    [JsonPropertyName("ilDiffs")]
    public List<IlDiffEntry> IlDiffs { get; set; } = [];

    [JsonPropertyName("checkedTypes")]
    public int CheckedTypes { get; set; }

    [JsonPropertyName("checkedMethods")]
    public int CheckedMethods { get; set; }

    [JsonPropertyName("checkedInstructions")]
    public int CheckedInstructions { get; set; }

    [JsonPropertyName("elapsedMs")]
    public long ElapsedMs { get; set; }
}

internal sealed record BatchFileError(string RelativePath, List<string> Errors);

internal sealed class BatchApplyResult
{
    [JsonPropertyName("passed")]
    public bool Passed { get; set; }

    [JsonPropertyName("plansProcessed")]
    public int PlansProcessed { get; set; }

    [JsonPropertyName("filesModified")]
    public int FilesModified { get; set; }

    [JsonPropertyName("totalRenames")]
    public int TotalRenames { get; set; }

    [JsonPropertyName("totalComments")]
    public int TotalComments { get; set; }

    [JsonPropertyName("fileErrors")]
    public List<BatchFileError> FileErrors { get; set; } = [];

    [JsonPropertyName("compileErrors")]
    public List<string> CompileErrors { get; set; } = [];

    [JsonPropertyName("ilDiffs")]
    public List<IlDiffEntry> IlDiffs { get; set; } = [];

    [JsonPropertyName("checkedTypes")]
    public int CheckedTypes { get; set; }

    [JsonPropertyName("checkedMethods")]
    public int CheckedMethods { get; set; }

    [JsonPropertyName("checkedInstructions")]
    public int CheckedInstructions { get; set; }

    [JsonPropertyName("elapsedMs")]
    public long ElapsedMs { get; set; }
}

internal sealed record SymbolCandidate(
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

internal sealed record NeighborTypeInfo(
    string FullType,
    string RelativePath,
    string AbsolutePath);

internal sealed record IncomingNeighborInfo(
    string FullType,
    string RelativePath,
    string AbsolutePath,
    int ReferenceCount);

internal sealed record MemberSummaryTarget(
    string Target,
    string Type,
    string Name,
    string[]? ParameterTypes,
    int Line,
    bool HasDocComment);

internal sealed class InspectResult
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

internal sealed record ScanFileEntry(
    string RelativePath,
    string AbsolutePath,
    string PrimaryType,
    bool IsOverride,
    int LineCount,
    int UninformativeLocals,
    int UninformativeParameters,
    int TotalUninformative,
    Dictionary<string, int> SampleCounts);

internal sealed class ScanResult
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

internal sealed record PolishManifestEntry(
    string RelativePath,
    string PrimaryType,
    string? PlanPath,
    int Renames,
    int Comments,
    string Model,
    string Run,
    string VerifiedAt);

internal sealed record PolishManifestDocument(
    int SchemaVersion,
    string Assembly,
    int Count,
    int WithEditsCount,
    List<PolishManifestEntry> Files);

internal sealed record PolishExportSummary(
    int ExportedCount,
    int PlansWritten,
    int EmptyPlansCount,
    int RemovedStaleFiles,
    string PlansDirectory,
    string ManifestPath);
// ReSharper restore NotAccessedPositionalProperty.Global
