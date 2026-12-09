using System.Text.Json.Serialization;

namespace Sfm.Tools.Commands.Reconstruction;

// The report properties are read by the JSON serializer and its external consumers.
// ReSharper disable NotAccessedPositionalProperty.Global
internal sealed record ArtifactIssue(int Line, string Rule, string Message);

internal sealed record NativeExclusion(long Address, string Name, string Reason);

internal sealed record NativeCoverage(int ExpectedMethods, int CheckedMethods, List<NativeExclusion> Exclusions);

internal sealed record CheckResult(
    List<ArtifactIssue> Artifacts,
    List<string> CompileErrors,
    List<string> ContractMismatches,
    List<string> SemanticMismatches,
    List<string> SemanticWarnings,
    NativeCoverage NativeCoverage,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    List<long>? RequestedExtraFacts = null)
{
    public bool Passed => Artifacts.Count == 0 &&
                          CompileErrors.Count == 0 &&
                          ContractMismatches.Count == 0 &&
                          SemanticMismatches.Count == 0;
}
