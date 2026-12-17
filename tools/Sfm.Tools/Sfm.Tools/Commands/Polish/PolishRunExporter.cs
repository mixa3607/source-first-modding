using Microsoft.Extensions.Logging;
using Sfm.Tools.Services;
using Sfm.Tools.Services.Polish;
using Sfm.Tools.Services.Serialization;

namespace Sfm.Tools.Commands.Polish;

internal sealed class PolishRunExporter(ISerializationService serializer, ILogger<PolishRunExporter> logger)
{
    private readonly ISerializationService _serializer = serializer;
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
            var plan = _serializer.Deserialize<PolishPlan?>(File.ReadAllText(item.PlanPath), SerializationFormat.Json)
                       ?? throw new InvalidDataException($"Polish plan '{item.PlanPath}' deserialized to null.");
            var hasEdits = plan.Renames.Count > 0 || plan.Comments.Count > 0;
            string? exportedPlanRelPath = null;

            if (hasEdits)
            {
                var relPlan = item.RelativePath + ".json";
                var destPath = PathSafety.ResolveWithin(plansDir, relPlan);
                PathSafety.EnsureNoSymlinks(plansDir, destPath);
                Directory.CreateDirectory(Path.GetDirectoryName(destPath)!);
                File.WriteAllText(
                    destPath,
                    _serializer.Serialize(plan) + "\n",
                    RunExportHelper.Utf8NoBom);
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

        var removedStale = RunExportHelper.RemoveStaleFiles(plansDir, "*.json", writtenFiles);
        var manifest = new PolishManifestDocument(
            SchemaVersion: 1,
            Assembly: assembly,
            Count: manifestEntries.Count,
            WithEditsCount: plansWritten,
            Files: manifestEntries);

        var manifestsDir = Path.Combine(fullOutputDir, "manifests");
        Directory.CreateDirectory(manifestsDir);
        var manifestPath = Path.Combine(manifestsDir, $"{assembly}.json");
        PathSafety.EnsureNoSymlinks(manifestsDir, manifestPath);
        File.WriteAllText(
            manifestPath,
            _serializer.Serialize(manifest) + "\n",
            RunExportHelper.Utf8NoBom);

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

    private Dictionary<string, SelectedPolishTask> CollectLatestPassed(string runsDir, string assembly)
    {
        var selected = new Dictionary<string, SelectedPolishTask>(StringComparer.Ordinal);

        foreach (var (runPath, summary) in RunExportHelper.EnumerateMatchingRuns<PolishRunSummaryJson>(
                     runsDir, assembly, _serializer, s => s.Assembly, s => s.Tasks is not null))
        {
            var runId = summary.BatchId ?? Path.GetFileName(runPath);
            var fallbackVerifiedAt = summary.FinishedAt ?? summary.StartedAt;
            var model = summary.Model ?? "unknown";

            foreach (var task in summary.Tasks!)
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

                var verifiedAt = task.FinishedAt ?? fallbackVerifiedAt
                    ?? throw new InvalidDataException($"Polish run '{runId}' is missing finishedAt/startedAt timestamp.");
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

    private static string ResolveTaskDirectory(string runPath, PolishRunTaskJson task) =>
        RunExportHelper.ResolveTaskDirectoryWithinRun(
            runPath,
            task.Directory,
            () =>
            {
                var prefix = $"{task.Index + 1:D2}-";
                return Directory.EnumerateDirectories(runPath)
                    .FirstOrDefault(d => Path.GetFileName(d).StartsWith(prefix, StringComparison.Ordinal));
            },
            task.RelativePath ?? $"task#{task.Index}");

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

// ReSharper disable NotAccessedPositionalProperty.Global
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
