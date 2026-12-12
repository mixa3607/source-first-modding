using System.Diagnostics;
using System.Text;
using System.Text.Json;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.Extensions.Logging;

namespace Sfm.Tools.Commands.Polish;

internal sealed class PolishService(ILogger<PolishService> logger)
{
    private static readonly JsonSerializerOptions ReadJsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
    };

    private static readonly JsonSerializerOptions WriteJsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
    };

    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    private readonly ILogger<PolishService> _logger = logger;

    public ScanResult Scan(string projectPath, string? overridesDir, int top)
    {
        var project = ProjectLoader.Load(projectPath, _logger);
        return CodeInspector.ScanProject(project, overridesDir, top);
    }

    public InspectResult Inspect(string projectPath, string targetPath, int maxIncoming)
    {
        var project = ProjectLoader.Load(projectPath, _logger);
        return CodeInspector.InspectFile(project, targetPath, maxIncoming);
    }

    public ApplyResult Apply(
        string projectPath,
        string targetPath,
        string planPath,
        string? outputPath,
        bool forbidNonPrivateParameters)
    {
        var sw = Stopwatch.StartNew();
        var fullTarget = Path.GetFullPath(targetPath);
        var result = new ApplyResult
        {
            TargetFile = fullTarget,
            OutputFile = outputPath is not null ? Path.GetFullPath(outputPath) : null,
        };

        var plan = DeserializePlan(File.ReadAllText(planPath), planPath);
        var project = ProjectLoader.Load(projectPath, _logger);
        var applied = PlanApplier.Apply(project, fullTarget, plan, forbidNonPrivateParameters);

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
            var baselineErrors = IlEquivalenceVerifier.VerifyBaselineCompiles(project.Compilation);
            if (baselineErrors.Count > 0)
            {
                result.CompileErrors.AddRange(baselineErrors);
                result.Passed = false;
                result.ElapsedMs = sw.ElapsedMilliseconds;
                return result;
            }

            result.Passed = true;
            if (outputPath is not null)
            {
                var fullOutput = Path.GetFullPath(outputPath);
                var originalTree = project.TreesByFullPath[fullTarget];
                WriteTextFile(fullOutput, applied.ModifiedSource!, originalTree.Encoding);
            }

            result.ElapsedMs = sw.ElapsedMilliseconds;
            return result;
        }

        var original = project.TreesByFullPath[fullTarget];
        var verification = IlEquivalenceVerifier.Verify(
            project.Compilation,
            original,
            applied.ModifiedSource!,
            project.ParseOptions,
            applied.AuthorizedParameterRenames,
            applied.AuthorizedLiftedLocalRenames,
            applied.TargetTypeFullNames);

        result.CompileErrors.AddRange(verification.CompileErrors);
        result.IlDiffs.AddRange(verification.Diffs);
        result.CheckedTypes = verification.CheckedTypes;
        result.CheckedMethods = verification.CheckedMethods;
        result.CheckedInstructions = verification.CheckedInstructions;
        result.Passed = verification.Passed;

        if (result.Passed && outputPath is not null)
        {
            var fullOutput = Path.GetFullPath(outputPath);
            WriteTextFile(fullOutput, applied.ModifiedSource!, original.Encoding);
        }

        result.ElapsedMs = sw.ElapsedMilliseconds;
        return result;
    }

    public BatchApplyResult ApplyBatch(
        string projectPath,
        string plansDir,
        string? outputDir,
        bool forbidNonPrivateParameters)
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

        var project = ProjectLoader.Load(projectPath, _logger);
        var fullOutputDir = Path.GetFullPath(outputDir ?? project.ProjectDir);
        var namedArgIndex = CodeInspector.BuildNamedArgumentIndex(project.Compilation);

        var modifiedFiles = new List<(string RelativePath, SyntaxTree OriginalTree, string ModifiedSource)>();
        var allAuthParams = new List<AuthorizedParameterRename>();
        var allAuthLifted = new List<AuthorizedLiftedLocalRename>();
        var allTargetTypes = new HashSet<string>(StringComparer.Ordinal);

        foreach (var (relativePlanPath, fullPlanPath) in planFiles)
        {
            result.PlansProcessed++;

            if (!relativePlanPath.EndsWith(".cs.json", StringComparison.Ordinal))
            {
                result.FileErrors.Add(new BatchFileError(
                    relativePlanPath,
                    [$"Plan file '{relativePlanPath}' must end with '.cs.json'."]));
                continue;
            }

            var relativeCsPath = relativePlanPath[..^".json".Length];
            var targetPath = ResolveInsideDirectory(project.ProjectDir, relativeCsPath, "project directory");

            PolishPlan plan;
            try
            {
                plan = DeserializePlan(File.ReadAllText(fullPlanPath), fullPlanPath);
            }
            catch (Exception error)
            {
                result.FileErrors.Add(new BatchFileError(relativeCsPath, [error.Message]));
                continue;
            }

            var applied = PlanApplier.Apply(
                project,
                targetPath,
                plan,
                forbidNonPrivateParameters,
                namedArgIndex);

            if (!applied.Success)
            {
                result.FileErrors.Add(new BatchFileError(relativeCsPath, [.. applied.ValidationErrors]));
                continue;
            }

            if (applied.AppliedRenames.Count == 0 && applied.AppliedComments == 0)
                continue;

            var originalTree = project.TreesByFullPath[targetPath];
            modifiedFiles.Add((relativeCsPath, originalTree, applied.ModifiedSource!));
            allAuthParams.AddRange(applied.AuthorizedParameterRenames);
            allAuthLifted.AddRange(applied.AuthorizedLiftedLocalRenames);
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
            var baselineErrors = IlEquivalenceVerifier.VerifyBaselineCompiles(project.Compilation);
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

        var verification = IlEquivalenceVerifier.VerifyCompilations(
            project.Compilation,
            afterCompilation,
            allAuthParams,
            allAuthLifted,
            allTargetTypes);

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

        foreach (var (relativeCsPath, originalTree, modifiedSource) in modifiedFiles)
        {
            var destPath = ResolveInsideDirectory(fullOutputDir, relativeCsPath, "output directory");
            WriteTextFile(destPath, modifiedSource, originalTree.Encoding);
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

    public PolishExportSummary Export(string runsDir, string outputDir, string assembly = "Assembly-CSharp")
    {
        var fullRunsDir = Path.GetFullPath(runsDir);
        if (!Directory.Exists(fullRunsDir))
            throw new DirectoryNotFoundException($"Runs directory not found at '{fullRunsDir}'.");

        var latestByFile = CollectLatestPassed(fullRunsDir, assembly);
        if (latestByFile.Count == 0)
            throw new InvalidDataException($"No passed polish tasks for '{assembly}' found in '{fullRunsDir}'.");

        var fullOutputDir = Path.GetFullPath(outputDir);
        var plansDir = Path.Combine(fullOutputDir, "plans", assembly);
        Directory.CreateDirectory(plansDir);

        var writtenFiles = new HashSet<string>(StringComparer.Ordinal);
        var manifestEntries = new List<PolishManifestEntry>(latestByFile.Count);
        var plansWritten = 0;
        var emptyPlansCount = 0;

        foreach (var item in latestByFile.Values.OrderBy(c => c.RelativePath, StringComparer.Ordinal))
        {
            var plan = DeserializePlan(File.ReadAllText(item.PlanPath), item.PlanPath);
            var hasEdits = plan.Renames.Count > 0 || plan.Comments.Count > 0;
            string? exportedPlanRelPath = null;

            if (hasEdits)
            {
                var relPlan = item.RelativePath + ".json";
                var destPath = ResolveInsideDirectory(plansDir, relPlan, "plans directory");
                Directory.CreateDirectory(Path.GetDirectoryName(destPath)!);
                File.WriteAllText(
                    destPath,
                    JsonSerializer.Serialize(plan, WriteJsonOptions) + "\n",
                    Utf8NoBom);
                writtenFiles.Add(destPath);
                exportedPlanRelPath = $"plans/{assembly}/{relPlan}";
                plansWritten++;
            }
            else
            {
                emptyPlansCount++;
            }

            manifestEntries.Add(new PolishManifestEntry(
                RelativePath: item.RelativePath,
                PrimaryType: item.PrimaryType,
                PlanPath: exportedPlanRelPath,
                Renames: plan.Renames.Count,
                Comments: plan.Comments.Count,
                Model: item.Model,
                Run: item.RunId,
                VerifiedAt: item.VerifiedAt));
        }

        var removedStale = RemoveStalePlans(plansDir, writtenFiles);
        var manifest = new PolishManifestDocument(
            SchemaVersion: 1,
            Assembly: assembly,
            Count: manifestEntries.Count,
            WithEditsCount: plansWritten,
            Files: manifestEntries);

        var manifestsDir = Path.Combine(fullOutputDir, "manifests");
        Directory.CreateDirectory(manifestsDir);
        var manifestPath = Path.Combine(manifestsDir, $"{assembly}.json");
        File.WriteAllText(
            manifestPath,
            JsonSerializer.Serialize(manifest, WriteJsonOptions) + "\n",
            Utf8NoBom);

        _logger.LogInformation(
            "Exported {Count} polish results ({Plans} plans written, {Empty} empty plans, {Stale} stale removed) to {PlansDir}",
            manifestEntries.Count,
            plansWritten,
            emptyPlansCount,
            removedStale,
            plansDir);

        return new PolishExportSummary(
            ExportedCount: manifestEntries.Count,
            PlansWritten: plansWritten,
            EmptyPlansCount: emptyPlansCount,
            RemovedStaleFiles: removedStale,
            PlansDirectory: plansDir,
            ManifestPath: manifestPath);
    }

    private static PolishPlan DeserializePlan(string json, string sourcePath)
    {
        return JsonSerializer.Deserialize<PolishPlan>(json, ReadJsonOptions)
               ?? throw new InvalidDataException($"Polish plan '{sourcePath}' deserialized to null.");
    }

    private static List<(string RelativePath, string FullPath)> EnumeratePlanFiles(string rootDir)
    {
        var files = new List<(string RelativePath, string FullPath)>();
        var rootWithSep = rootDir.EndsWith(Path.DirectorySeparatorChar)
            ? rootDir
            : rootDir + Path.DirectorySeparatorChar;

        void Walk(string dir)
        {
            var dirInfo = new DirectoryInfo(dir);
            if ((dirInfo.Attributes & FileAttributes.ReparsePoint) != 0)
                throw new InvalidDataException($"Refusing to traverse symlinked directory inside plans: '{dir}'.");

            foreach (var entry in dirInfo.EnumerateFileSystemInfos().OrderBy(e => e.Name, StringComparer.Ordinal))
            {
                if ((entry.Attributes & FileAttributes.ReparsePoint) != 0)
                    throw new InvalidDataException($"Refusing to read symlinked entry inside plans: '{entry.FullName}'.");

                if (entry is DirectoryInfo subDir)
                {
                    Walk(subDir.FullName);
                }
                else if (entry is FileInfo file && file.Name.EndsWith(".json", StringComparison.Ordinal))
                {
                    var full = Path.GetFullPath(file.FullName);
                    if (!full.StartsWith(rootWithSep, StringComparison.Ordinal))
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

    private static string ResolveInsideDirectory(string rootDir, string relativePath, string label)
    {
        var normalized = relativePath.Replace('\\', '/');
        if (string.IsNullOrWhiteSpace(normalized) ||
            normalized.StartsWith('/') ||
            Path.IsPathRooted(normalized))
        {
            throw new InvalidDataException($"Path '{relativePath}' must be relative to {label}.");
        }

        var fullRoot = Path.GetFullPath(rootDir);
        var rootWithSep = fullRoot.EndsWith(Path.DirectorySeparatorChar)
            ? fullRoot
            : fullRoot + Path.DirectorySeparatorChar;
        var candidate = Path.GetFullPath(Path.Combine(fullRoot, normalized.Replace('/', Path.DirectorySeparatorChar)));

        if (!candidate.StartsWith(rootWithSep, StringComparison.Ordinal))
            throw new InvalidDataException($"Path '{relativePath}' escapes {label}: '{candidate}'.");

        return candidate;
    }

    private static void WriteTextFile(string destinationPath, string content, Encoding? encoding)
    {
        var dir = Path.GetDirectoryName(destinationPath);
        if (!string.IsNullOrEmpty(dir))
            Directory.CreateDirectory(dir);
        _ = encoding;
        File.WriteAllText(destinationPath, content, Utf8NoBom);
    }

    private static Dictionary<string, SelectedPolishTask> CollectLatestPassed(string runsDir, string assembly)
    {
        var selected = new Dictionary<string, SelectedPolishTask>(StringComparer.Ordinal);

        foreach (var runPath in Directory.EnumerateDirectories(runsDir).OrderBy(Path.GetFileName, StringComparer.Ordinal))
        {
            var summaryPath = Path.Combine(runPath, "summary.json");
            if (!File.Exists(summaryPath))
                continue;

            var summary = JsonSerializer.Deserialize<PolishRunSummaryJson>(File.ReadAllText(summaryPath), ReadJsonOptions);
            if (summary?.Tasks is null)
                continue;

            var runAssembly = string.IsNullOrWhiteSpace(summary.Assembly) ? "Assembly-CSharp" : summary.Assembly;
            if (!string.Equals(runAssembly, assembly, StringComparison.OrdinalIgnoreCase))
                continue;

            var runId = summary.BatchId ?? Path.GetFileName(runPath);
            var fallbackVerifiedAt = summary.FinishedAt ?? summary.StartedAt ?? runId;
            var model = summary.Model ?? "unknown";

            foreach (var task in summary.Tasks)
            {
                if (!string.Equals(task.Status, "passed", StringComparison.Ordinal))
                    continue;
                if (string.IsNullOrWhiteSpace(task.RelativePath))
                    continue;

                var relPath = NormalizeRelativeCsPath(task.RelativePath);
                var taskDir = ResolveTaskDirectory(runPath, task);
                var planPath = Path.Combine(taskDir, "plan.json");
                if (!File.Exists(planPath))
                    throw new FileNotFoundException($"Missing plan.json for '{relPath}' in run '{runId}'.", planPath);

                var verifiedAt = task.FinishedAt ?? fallbackVerifiedAt;
                var primaryType = string.IsNullOrWhiteSpace(task.PrimaryType)
                    ? Path.GetFileNameWithoutExtension(relPath)
                    : task.PrimaryType;

                if (!selected.TryGetValue(relPath, out var prev) ||
                    string.CompareOrdinal(verifiedAt, prev.VerifiedAt) >= 0)
                {
                    selected[relPath] = new SelectedPolishTask(
                        RelativePath: relPath,
                        PrimaryType: primaryType,
                        RunId: runId,
                        VerifiedAt: verifiedAt,
                        Model: model,
                        PlanPath: planPath);
                }
            }
        }

        return selected;
    }

    private static string NormalizeRelativeCsPath(string rawPath)
    {
        var normalized = rawPath.Trim().Replace('\\', '/');
        if (normalized.StartsWith('/') || Path.IsPathRooted(normalized) ||
            normalized.Split('/').Any(part => part is "" or "." or ".."))
        {
            throw new InvalidDataException($"Invalid relative C# path in polish summary: '{rawPath}'.");
        }

        if (!normalized.EndsWith(".cs", StringComparison.Ordinal))
            throw new InvalidDataException($"Polish summary entry is not a .cs file: '{rawPath}'.");

        return normalized;
    }

    private static string ResolveTaskDirectory(string runPath, PolishRunTaskJson task)
    {
        if (!string.IsNullOrWhiteSpace(task.Directory))
        {
            var combined = Path.IsPathRooted(task.Directory)
                ? task.Directory
                : Path.Combine(runPath, task.Directory);
            if (Directory.Exists(combined))
                return combined;
        }

        var prefix = $"{task.Index + 1:D2}-";
        var match = Directory.EnumerateDirectories(runPath)
            .FirstOrDefault(d => Path.GetFileName(d).StartsWith(prefix, StringComparison.Ordinal));
        return match ?? throw new DirectoryNotFoundException(
            $"Could not find task directory for '{task.RelativePath}' in '{runPath}'.");
    }

    private static int RemoveStalePlans(string plansDir, HashSet<string> keep)
    {
        var removed = 0;
        foreach (var file in Directory.EnumerateFiles(plansDir, "*.json", SearchOption.AllDirectories))
        {
            var full = Path.GetFullPath(file);
            if (keep.Contains(full))
                continue;
            File.Delete(full);
            removed++;
        }

        foreach (var dir in Directory.EnumerateDirectories(plansDir, "*", SearchOption.AllDirectories)
                     .OrderByDescending(d => d.Length))
        {
            if (!Directory.EnumerateFileSystemEntries(dir).Any())
                Directory.Delete(dir);
        }

        return removed;
    }

    private sealed record SelectedPolishTask(
        string RelativePath,
        string PrimaryType,
        string RunId,
        string VerifiedAt,
        string Model,
        string PlanPath);

    // ReSharper disable ClassNeverInstantiated.Local
    // ReSharper disable UnusedAutoPropertyAccessor.Local
    private sealed class PolishRunSummaryJson
    {
        public string? BatchId { get; set; }
        public string? Assembly { get; set; }
        public string? StartedAt { get; set; }
        public string? FinishedAt { get; set; }
        public string? Model { get; set; }
        public List<PolishRunTaskJson>? Tasks { get; set; }
    }

    private sealed class PolishRunTaskJson
    {
        public int Index { get; set; }
        public string? RelativePath { get; set; }
        public string? PrimaryType { get; set; }
        public string? Directory { get; set; }
        public string? Status { get; set; }
        public string? FinishedAt { get; set; }
    }
    // ReSharper restore UnusedAutoPropertyAccessor.Local
    // ReSharper restore ClassNeverInstantiated.Local
}
