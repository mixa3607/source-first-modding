using System.Text.Json.Serialization;
using JetBrains.Annotations;
using Microsoft.CodeAnalysis.CSharp;
using Sfm.Tools.Services.Il2Cpp;
using Sfm.Tools.Services.Reconstruction.Analysis;

namespace Sfm.Tools.Services.Reconstruction.Verification;

[UsedImplicitly(ImplicitUseTargetFlags.WithMembers)]
public sealed record CheckResult(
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

[UsedImplicitly(ImplicitUseTargetFlags.WithMembers)]
public sealed record IcfAliasRule(
    string Native,
    IReadOnlyList<string> Aliases);

public sealed record Il2CppVerificationOptions(
    string FullType,
    string Source,
    string Assembly,
    string Il2CppDatabasePath,
    string GameAssemblyPath,
    string Cpp2IlOutputDir,
    string ReferenceCacheDir,
    NativeFacts? Facts,
    ExtraNativeFacts? ExtraFacts = null,
    IReadOnlyDictionary<string, HashSet<string>>? IcfAliases = null,
    IReadOnlySet<string>? UserAssemblies = null,
    LanguageVersion LanguageVersion = LanguageVersion.CSharp9);

public sealed record MonoVerificationOptions(
    string FullType,
    string Source,
    string Assembly,
    string ManagedDir,
    string ReferenceCacheDir,
    LanguageVersion LanguageVersion = LanguageVersion.CSharp9);
