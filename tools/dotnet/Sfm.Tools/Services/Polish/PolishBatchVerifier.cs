using Microsoft.CodeAnalysis;
using Sfm.Common.Services;
using Sfm.Common.Services.Serialization;
using Sfm.Tools.Services.Polish.Analysis;
using Sfm.Tools.Services.Polish.Planning;
using Sfm.Tools.Services.Polish.Verification;
using Sfm.Tools.Services.Roslyn;

namespace Sfm.Tools.Services.Polish;

internal sealed record AppliedPolishPlanEntry(
    string RelativePlanPath,
    string RelativeCsPath,
    SyntaxTree OriginalTree,
    PlanApplicationOutput Applied);

internal sealed class PolishBatchVerifier(
    SerializationService serializer,
    PolishPlanApplier planApplier,
    IlEquivalenceVerifier ilVerifier)
{
    private readonly SerializationService _serializer = serializer;
    private readonly PolishPlanApplier _planApplier = planApplier;
    private readonly IlEquivalenceVerifier _ilVerifier = ilVerifier;

    public static List<(string RelativePath, string FullPath)> EnumeratePlanFiles(string rootDir) =>
        Directory.EnumerateFiles(rootDir, "*.json", SearchOption.AllDirectories)
            .Select(Path.GetFullPath)
            .Select(full => (RelativePath: PathSafety.GetRelativeUnixPath(rootDir, full), FullPath: full))
            .OrderBy(static item => item.RelativePath, StringComparer.Ordinal)
            .ToList();

    public PolishPlan DeserializePlan(string json, string sourcePath) =>
        _serializer.DeserializeJson<PolishPlan?>(json)
        ?? throw new InvalidDataException($"Polish plan '{sourcePath}' deserialized to null.");

    public PlanApplicationOutput ApplyPlan(
        LoadedProject project,
        string targetPath,
        PolishPlan plan,
        CompilationReferenceIndex referenceIndex,
        bool renameObfuscatedPrivateMembers) =>
        _planApplier.Apply(
            project,
            targetPath,
            plan,
            referenceIndex,
            renameObfuscatedPrivateMembers);

    public IlVerificationResult VerifyGroup(
        LoadedProject project,
        IReadOnlyList<AppliedPolishPlanEntry> group,
        bool scopeToTargetTypes = false)
    {
        if (group.Count == 0)
        {
            var baselineErrors = _ilVerifier.VerifyBaselineCompiles(project.Compilation);
            return new IlVerificationResult(baselineErrors.Count == 0, baselineErrors, [], 0, 0, 0);
        }

        var edits = new List<(SyntaxTree, string)>(group.Count);
        var authParams = new List<AuthorizedParameterRename>();
        var authLifted = new List<AuthorizedLiftedLocalRename>();
        var authPrivate = new List<AuthorizedPrivateMemberRename>();
        var targetTypes = new HashSet<string>(StringComparer.Ordinal);

        foreach (var item in group)
        {
            edits.Add((item.OriginalTree, item.Applied.ModifiedSource!));
            authParams.AddRange(item.Applied.AuthorizedParameterRenames);
            authLifted.AddRange(item.Applied.AuthorizedLiftedLocalRenames);
            authPrivate.AddRange(item.Applied.AuthorizedPrivateMemberRenames);
            targetTypes.UnionWith(item.Applied.TargetTypeFullNames);
        }

        return _ilVerifier.Verify(
            project.Compilation,
            edits,
            project.ParseOptions,
            authParams,
            authLifted,
            targetTypes,
            authPrivate,
            scopeToTargetTypes);
    }
}
