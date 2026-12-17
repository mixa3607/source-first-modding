using System.Diagnostics;
using System.Text.Json.Serialization;
using JetBrains.Annotations;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.Extensions.Logging;
using Sfm.Tools.Services;
using Sfm.Tools.Services.Polish;
using Sfm.Tools.Services.Polish.Analysis;
using Sfm.Tools.Services.Polish.Planning;
using Sfm.Tools.Services.Polish.Verification;
using Sfm.Tools.Services.Roslyn;
using Sfm.Tools.Services.Serialization;

namespace Sfm.Tools.Commands.Polish;

[UsedImplicitly(ImplicitUseTargetFlags.WithMembers)]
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

[UsedImplicitly(ImplicitUseTargetFlags.WithMembers)]
internal sealed record BatchFileError(string RelativePath, List<string> Errors);

[UsedImplicitly(ImplicitUseTargetFlags.WithMembers)]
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

internal sealed class PolishService(
    ISerializationService serializer,
    IProjectLoader projectLoader,
    ICompilationReferenceIndexBuilder indexBuilder,
    IPolishCodeInspector codeInspector,
    IPolishPlanApplier planApplier,
    IIlEquivalenceVerifier ilVerifier,
    ILogger<PolishService> logger)
{
    private readonly ISerializationService _serializer = serializer;
    private readonly IProjectLoader _projectLoader = projectLoader;
    private readonly ICompilationReferenceIndexBuilder _indexBuilder = indexBuilder;
    private readonly IPolishCodeInspector _codeInspector = codeInspector;
    private readonly IPolishPlanApplier _planApplier = planApplier;
    private readonly IIlEquivalenceVerifier _ilVerifier = ilVerifier;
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

        if (applied.AppliedRenames.Count == 0 && applied.AppliedComments == 0)
        {
            var baselineErrors = _ilVerifier.VerifyBaselineCompiles(project.Compilation);
            if (baselineErrors.Count > 0)
            {
                result.CompileErrors.AddRange(baselineErrors);
                result.Passed = false;
                result.ElapsedMs = sw.ElapsedMilliseconds;
                return result;
            }

            result.Passed = true;
            if (outputPath is not null)
                WriteTextFile(Path.GetFullPath(outputPath), applied.ModifiedSource!);

            result.ElapsedMs = sw.ElapsedMilliseconds;
            return result;
        }

        var original = project.TreesByFullPath[fullTarget];
        var verification = _ilVerifier.Verify(
            project.Compilation,
            original,
            applied.ModifiedSource!,
            project.ParseOptions,
            applied.AuthorizedParameterRenames,
            applied.AuthorizedLiftedLocalRenames,
            applied.TargetTypeFullNames,
            applied.AuthorizedPrivateMemberRenames);

        result.CompileErrors.AddRange(verification.CompileErrors);
        result.IlDiffs.AddRange(verification.Diffs);
        result.CheckedTypes = verification.CheckedTypes;
        result.CheckedMethods = verification.CheckedMethods;
        result.CheckedInstructions = verification.CheckedInstructions;
        result.Passed = verification.Passed;

        if (result.Passed && outputPath is not null)
            WriteTextFile(Path.GetFullPath(outputPath), applied.ModifiedSource!);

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
            var targetPath = PathSafety.ResolveWithin(project.ProjectDir, relativeCsPath);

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

        if (modifiedFiles.Count == 0)
        {
            var baselineErrors = _ilVerifier.VerifyBaselineCompiles(project.Compilation);
            if (baselineErrors.Count > 0)
            {
                result.CompileErrors.AddRange(baselineErrors);
                result.Passed = false;
                result.ElapsedMs = sw.ElapsedMilliseconds;
                return result;
            }

            result.Passed = true;
            result.ElapsedMs = sw.ElapsedMilliseconds;
            return result;
        }

        var afterCompilation = project.Compilation;
        foreach (var (_, originalTree, modifiedSource) in modifiedFiles)
        {
            var modifiedTree = CSharpSyntaxTree.ParseText(
                modifiedSource,
                project.ParseOptions,
                path: originalTree.FilePath,
                encoding: originalTree.Encoding);
            afterCompilation = afterCompilation.ReplaceSyntaxTree(originalTree, modifiedTree);
        }

        var verification = _ilVerifier.VerifyCompilations(
            project.Compilation,
            afterCompilation,
            allAuthParams,
            allAuthLifted,
            allTargetTypes,
            allAuthPrivateMembers);

        result.CompileErrors.AddRange(verification.CompileErrors);
        result.IlDiffs.AddRange(verification.Diffs);
        result.CheckedTypes = verification.CheckedTypes;
        result.CheckedMethods = verification.CheckedMethods;
        result.CheckedInstructions = verification.CheckedInstructions;
        result.Passed = verification.Passed;

        if (!result.Passed)
        {
            result.ElapsedMs = sw.ElapsedMilliseconds;
            return result;
        }

        foreach (var (relativeCsPath, _, modifiedSource) in modifiedFiles)
        {
            var destPath = PathSafety.ResolveWithin(fullOutputDir, relativeCsPath);
            PathSafety.EnsureNoSymlinks(fullOutputDir, destPath);
            WriteTextFile(destPath, modifiedSource);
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

    private PolishPlan DeserializePlan(string json, string sourcePath) =>
        _serializer.Deserialize<PolishPlan?>(json, SerializationFormat.Json)
        ?? throw new InvalidDataException($"Polish plan '{sourcePath}' deserialized to null.");

    private static List<(string RelativePath, string FullPath)> EnumeratePlanFiles(string rootDir)
    {
        var files = new List<(string RelativePath, string FullPath)>();

        void Walk(string dir)
        {
            var dirInfo = new DirectoryInfo(dir);
            if (dirInfo.LinkTarget is not null)
                throw new InvalidDataException($"Refusing to traverse symlinked directory inside plans: '{dir}'.");

            foreach (var entry in dirInfo.EnumerateFileSystemInfos().OrderBy(e => e.Name, StringComparer.Ordinal))
            {
                if (entry.LinkTarget is not null)
                    throw new InvalidDataException($"Refusing to read symlinked entry inside plans: '{entry.FullName}'.");

                if (entry is DirectoryInfo subDir)
                {
                    Walk(subDir.FullName);
                }
                else if (entry is FileInfo file && file.Name.EndsWith(".json", StringComparison.Ordinal))
                {
                    var full = Path.GetFullPath(file.FullName);
                    if (!PathSafety.IsWithinRoot(rootDir, full))
                        throw new InvalidDataException($"Plan file escapes plans directory: '{full}'.");

                    var rel = Path.GetRelativePath(rootDir, full).Replace('\\', '/');
                    files.Add((rel, full));
                }
            }
        }

        Walk(rootDir);
        files.Sort((a, b) => string.CompareOrdinal(a.RelativePath, b.RelativePath));
        return files;
    }

    private static void WriteTextFile(string destinationPath, string content)
    {
        var dir = Path.GetDirectoryName(destinationPath);
        if (!string.IsNullOrEmpty(dir))
            Directory.CreateDirectory(dir);
        File.WriteAllText(destinationPath, content, RunExportHelper.Utf8NoBom);
    }
}
