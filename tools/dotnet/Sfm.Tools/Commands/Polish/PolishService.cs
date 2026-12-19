using System.Diagnostics;
using System.Text.Json.Serialization;
using JetBrains.Annotations;
using Microsoft.CodeAnalysis;
using Microsoft.Extensions.Logging;
using Sfm.Common.Services;
using Sfm.Tools.Services.Polish;
using Sfm.Tools.Services.Polish.Analysis;
using Sfm.Tools.Services.Polish.Planning;
using Sfm.Tools.Services.Polish.Verification;
using Sfm.Tools.Services.Roslyn;
using Sfm.Common.Services.Serialization;

namespace Sfm.Tools.Commands.Polish;

[UsedImplicitly(ImplicitUseTargetFlags.WithMembers)]
internal abstract class PolishVerificationResult
{
    [JsonPropertyName("passed")]
    public bool Passed { get; set; }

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

    public void RecordVerification(IlVerificationResult verification)
    {
        CompileErrors.AddRange(verification.CompileErrors);
        IlDiffs.AddRange(verification.Diffs);
        CheckedTypes = verification.CheckedTypes;
        CheckedMethods = verification.CheckedMethods;
        CheckedInstructions = verification.CheckedInstructions;
        Passed = verification.Passed;
    }
}

[UsedImplicitly(ImplicitUseTargetFlags.WithMembers)]
internal sealed class ApplyResult : PolishVerificationResult
{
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
}

[UsedImplicitly(ImplicitUseTargetFlags.WithMembers)]
internal sealed record BatchFileError(string RelativePath, List<string> Errors);

[UsedImplicitly(ImplicitUseTargetFlags.WithMembers)]
internal sealed class BatchApplyResult : PolishVerificationResult
{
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
}

internal sealed class PolishService(
    SerializationService serializer,
    ProjectLoader projectLoader,
    CompilationReferenceIndexBuilder indexBuilder,
    PolishCodeInspector codeInspector,
    PolishPlanApplier planApplier,
    IlEquivalenceVerifier ilVerifier,
    ILogger<PolishService> logger)
{
    private readonly SerializationService _serializer = serializer;
    private readonly ProjectLoader _projectLoader = projectLoader;
    private readonly CompilationReferenceIndexBuilder _indexBuilder = indexBuilder;
    private readonly PolishCodeInspector _codeInspector = codeInspector;
    private readonly PolishPlanApplier _planApplier = planApplier;
    private readonly IlEquivalenceVerifier _ilVerifier = ilVerifier;
    private readonly ILogger<PolishService> _logger = logger;

    public ScanResult Scan(string projectPath, string? overridesDir, int top, bool renameObfuscatedPrivateMembers = false)
    {
        var project = _projectLoader.Load(projectPath);
        return _codeInspector.ScanProject(project, overridesDir, top, renameObfuscatedPrivateMembers);
    }

    public InspectResult Inspect(
        string projectPath,
        string targetPath,
        int maxIncoming,
        bool renameObfuscatedPrivateMembers = false)
    {
        var project = _projectLoader.Load(projectPath);
        return _codeInspector.InspectFile(project, targetPath, maxIncoming, renameObfuscatedPrivateMembers);
    }

    public ApplyResult Apply(
        string projectPath,
        string targetPath,
        string planPath,
        string? outputPath,
        bool renameObfuscatedPrivateMembers = false)
    {
        var sw = Stopwatch.StartNew();
        var fullTarget = Path.GetFullPath(targetPath);
        var result = new ApplyResult
        {
            TargetFile = fullTarget,
            OutputFile = outputPath is not null ? Path.GetFullPath(outputPath) : null,
        };

        var plan = DeserializePlan(File.ReadAllText(planPath), planPath);
        var project = _projectLoader.Load(projectPath);
        var applied = _planApplier.Apply(
            project,
            fullTarget,
            plan,
            renameObfuscatedPrivateMembers: renameObfuscatedPrivateMembers);

        result.AppliedRenames.AddRange(applied.AppliedRenames);
        result.AppliedComments = applied.AppliedComments;

        if (!applied.Success)
        {
            result.ValidationErrors.AddRange(applied.ValidationErrors);
            result.ElapsedMs = sw.ElapsedMilliseconds;
            return result;
        }

        IReadOnlyList<(SyntaxTree OriginalTree, string ModifiedSource)> edits =
            applied.AppliedRenames.Count == 0 && applied.AppliedComments == 0
                ? []
                : [(project.TreesByFullPath[fullTarget], applied.ModifiedSource!)];

        var verification = VerifyEdits(
            project,
            edits,
            applied.AuthorizedParameterRenames,
            applied.AuthorizedLiftedLocalRenames,
            applied.TargetTypeFullNames,
            applied.AuthorizedPrivateMemberRenames);

        result.RecordVerification(verification);

        if (result.Passed && outputPath is not null)
            FileOps.WriteAllTextUtf8(Path.GetFullPath(outputPath), applied.ModifiedSource!);

        result.ElapsedMs = sw.ElapsedMilliseconds;
        return result;
    }

    public BatchApplyResult ApplyBatch(
        string projectPath,
        string plansDir,
        string? outputDir,
        bool renameObfuscatedPrivateMembers = false)
    {
        var sw = Stopwatch.StartNew();
        var result = new BatchApplyResult();

        var fullPlansDir = Path.GetFullPath(plansDir);
        if (!Directory.Exists(fullPlansDir))
        {
            result.Passed = true;
            result.ElapsedMs = sw.ElapsedMilliseconds;
            return result;
        }

        var planFiles = EnumeratePlanFiles(fullPlansDir);
        if (planFiles.Count == 0)
        {
            result.Passed = true;
            result.ElapsedMs = sw.ElapsedMilliseconds;
            return result;
        }

        var project = _projectLoader.Load(projectPath);
        var fullOutputDir = Path.GetFullPath(outputDir ?? project.ProjectDir);
        var referenceIndex = _indexBuilder.Build(
            project.Compilation,
            includeNamedArguments: true,
            includeStringLiterals: renameObfuscatedPrivateMembers);

        var modifiedFiles = new List<(string RelativePath, SyntaxTree OriginalTree, string ModifiedSource)>();
        var allAuthParams = new List<AuthorizedParameterRename>();
        var allAuthLifted = new List<AuthorizedLiftedLocalRename>();
        var allAuthPrivateMembers = new List<AuthorizedPrivateMemberRename>();
        var allTargetTypes = new HashSet<string>(StringComparer.Ordinal);

        foreach (var (relativePlanPath, fullPlanPath) in planFiles)
        {
            result.PlansProcessed++;

            if (!relativePlanPath.EndsWith(".cs.json", StringComparison.Ordinal))
            {
                result.FileErrors.Add(new BatchFileError(
                    relativePlanPath,
                    [$"Plan file '{relativePlanPath}' must end with '.cs.json'.",]));
                continue;
            }

            var relativeCsPath = relativePlanPath[..^".json".Length];
            var targetPath = Path.GetFullPath(Path.Combine(project.ProjectDir, relativeCsPath));

            PolishPlan plan;
            try
            {
                plan = DeserializePlan(File.ReadAllText(fullPlanPath), fullPlanPath);
            }
            catch (Exception error)
            {
                result.FileErrors.Add(new BatchFileError(relativeCsPath, [error.Message,]));
                continue;
            }

            var applied = _planApplier.Apply(
                project,
                targetPath,
                plan,
                referenceIndex,
                renameObfuscatedPrivateMembers);

            if (!applied.Success)
            {
                result.FileErrors.Add(new BatchFileError(relativeCsPath, [.. applied.ValidationErrors,]));
                continue;
            }

            if (applied.AppliedRenames.Count == 0 && applied.AppliedComments == 0)
                continue;

            var originalTree = project.TreesByFullPath[targetPath];
            modifiedFiles.Add((relativeCsPath, originalTree, applied.ModifiedSource!));
            allAuthParams.AddRange(applied.AuthorizedParameterRenames);
            allAuthLifted.AddRange(applied.AuthorizedLiftedLocalRenames);
            allAuthPrivateMembers.AddRange(applied.AuthorizedPrivateMemberRenames);
            allTargetTypes.UnionWith(applied.TargetTypeFullNames);
            result.TotalRenames += applied.AppliedRenames.Count;
            result.TotalComments += applied.AppliedComments;
        }

        if (result.FileErrors.Count > 0)
        {
            result.Passed = false;
            result.ElapsedMs = sw.ElapsedMilliseconds;
            return result;
        }

        var edits = modifiedFiles
            .Select(f => (f.OriginalTree, f.ModifiedSource))
            .ToList();

        var verification = VerifyEdits(
            project,
            edits,
            allAuthParams,
            allAuthLifted,
            allTargetTypes,
            allAuthPrivateMembers);

        result.RecordVerification(verification);

        if (!result.Passed || modifiedFiles.Count == 0)
        {
            result.ElapsedMs = sw.ElapsedMilliseconds;
            return result;
        }

        foreach (var (relativeCsPath, _, modifiedSource) in modifiedFiles)
        {
            var destPath = Path.GetFullPath(Path.Combine(fullOutputDir, relativeCsPath));
            FileOps.WriteAllTextUtf8(destPath, modifiedSource);
        }

        result.FilesModified = modifiedFiles.Count;
        result.ElapsedMs = sw.ElapsedMilliseconds;

        _logger.LogInformation(
            "Applied {Plans} polish plans ({Modified} files modified, {Renames} renames, {Comments} comments) in {ElapsedMs} ms",
            result.PlansProcessed,
            result.FilesModified,
            result.TotalRenames,
            result.TotalComments,
            result.ElapsedMs);

        return result;
    }

    private IlVerificationResult VerifyEdits(
        LoadedProject project,
        IReadOnlyList<(SyntaxTree OriginalTree, string ModifiedSource)> edits,
        IReadOnlyList<AuthorizedParameterRename> authorizedParamRenames,
        IReadOnlyList<AuthorizedLiftedLocalRename> authorizedLiftedRenames,
        IReadOnlySet<string> targetTypeFullNames,
        IReadOnlyList<AuthorizedPrivateMemberRename> authorizedPrivateMemberRenames)
    {
        if (edits.Count == 0)
        {
            var baselineErrors = _ilVerifier.VerifyBaselineCompiles(project.Compilation);
            return new IlVerificationResult(baselineErrors.Count == 0, baselineErrors, [], 0, 0, 0);
        }

        return _ilVerifier.Verify(
            project.Compilation,
            edits,
            project.ParseOptions,
            authorizedParamRenames,
            authorizedLiftedRenames,
            targetTypeFullNames,
            authorizedPrivateMemberRenames);
    }

    private PolishPlan DeserializePlan(string json, string sourcePath) =>
        _serializer.DeserializeJson<PolishPlan?>(json)
        ?? throw new InvalidDataException($"Polish plan '{sourcePath}' deserialized to null.");

    private static List<(string RelativePath, string FullPath)> EnumeratePlanFiles(string rootDir) =>
        Directory.EnumerateFiles(rootDir, "*.json", SearchOption.AllDirectories)
            .Select(Path.GetFullPath)
            .Select(full => (RelativePath: PathSafety.GetRelativeUnixPath(rootDir, full), FullPath: full))
            .OrderBy(item => item.RelativePath, StringComparer.Ordinal)
            .ToList();
}
