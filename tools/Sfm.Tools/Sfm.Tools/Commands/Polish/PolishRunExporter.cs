using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Sfm.Tools.Services;

namespace Sfm.Tools.Commands.Polish;

internal sealed class PolishRunExporter(ILogger<PolishRunExporter> logger)
{
    private static readonly JsonSerializerOptions WriteJsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
    };

    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    private readonly ILogger<PolishRunExporter> _logger = logger;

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
            var plan = PolishService.DeserializePlan(File.ReadAllText(item.PlanPath), item.PlanPath);
            var hasEdits = plan.Renames.Count > 0 || plan.Comments.Count > 0;
            string? exportedPlanRelPath = null;

            if (hasEdits)
            {
                var relPlan = item.RelativePath + ".json";
                var destPath = PolishService.ResolveInsideDirectory(plansDir, relPlan, "plans directory");
                PathSafety.EnsureNoSymlinks(plansDir, destPath);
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

    private static Dictionary<string, SelectedPolishTask> CollectLatestPassed(string runsDir, string assembly)
    {
        var selected = new Dictionary<string, SelectedPolishTask>(StringComparer.Ordinal);

        foreach (var runPath in Directory.EnumerateDirectories(runsDir).OrderBy(Path.GetFileName, StringComparer.Ordinal))
        {
            var summaryPath = Path.Combine(runPath, "summary.json");
            if (!File.Exists(summaryPath))
                continue;

            var summary = JsonSerializer.Deserialize<PolishRunSummaryJson>(
                File.ReadAllText(summaryPath),
                PolishService.ReadJsonOptions);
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
