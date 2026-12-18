using JetBrains.Annotations;
using Microsoft.Extensions.Logging;
using Sfm.Common.Services;
using Sfm.Tools.Services;
using Sfm.Tools.Services.Polish;
using Sfm.Common.Services.Serialization;

namespace Sfm.Tools.Commands.Polish;

internal sealed class PolishRunExporter(ISerializationService serializer, ILogger<PolishRunExporter> logger)
{
    private readonly ISerializationService _serializer = serializer;
    private readonly ILogger<PolishRunExporter> _logger = logger;

    public PolishExportSummary Export(string runsDir, string outputDir, string assembly = "Assembly-CSharp")
    {
        var latestByFile = RunExportHelper.CollectLatestPassed<PolishRunTaskJson>(
            runsDir,
            assembly,
            taskKindLabel: "polish",
            requiredArtifactFileName: "plan.json",
            _serializer,
            getStatus: t => t.Status,
            getKey: t => string.IsNullOrWhiteSpace(t.RelativePath) ? null : NormalizeRelativeCsPath(t.RelativePath),
            resolveTaskDir: ResolveTaskDirectory,
            getTaskFinishedAt: t => t.FinishedAt);

        var fullOutputDir = Path.GetFullPath(outputDir);
        var plansDir = Path.Combine(fullOutputDir, "plans", assembly);
        Directory.CreateDirectory(plansDir);

        var writtenFiles = new HashSet<string>(StringComparer.Ordinal);
        var manifestEntries = new List<PolishManifestEntry>(latestByFile.Count);
        var plansWritten = 0;
        var emptyPlansCount = 0;

        foreach (var item in latestByFile.Values.OrderBy(c => c.Key, StringComparer.Ordinal))
        {
            var plan = _serializer.Deserialize<PolishPlan?>(File.ReadAllText(item.ArtifactPath), SerializationFormat.Json)
                       ?? throw new InvalidDataException($"Polish plan '{item.ArtifactPath}' deserialized to null.");
            var hasEdits = plan.Renames.Count > 0 || plan.Comments.Count > 0;
            string? exportedPlanRelPath = null;

            if (hasEdits)
            {
                var relPlan = item.Key + ".json";
                var destPath = RunExportHelper.WriteArtifactWithin(plansDir, relPlan, _serializer.Serialize(plan) + "\n");
                writtenFiles.Add(destPath);
                exportedPlanRelPath = $"plans/{assembly}/{relPlan}";
                plansWritten++;
            }
            else
            {
                emptyPlansCount++;
            }

            var primaryType = string.IsNullOrWhiteSpace(item.Task.PrimaryType)
                ? Path.GetFileNameWithoutExtension(item.Key)
                : item.Task.PrimaryType;

            manifestEntries.Add(new PolishManifestEntry(
                RelativePath: item.Key,
                PrimaryType: primaryType,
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
        var manifestPath = RunExportHelper.WriteManifest(fullOutputDir, assembly, manifest, _serializer);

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

    private static string NormalizeRelativeCsPath(string rawPath)
    {
        var normalized = PathSafety.NormalizeRelativePath(rawPath);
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

    [UsedImplicitly(ImplicitUseTargetFlags.WithMembers)]
    private sealed class PolishRunTaskJson
    {
        public int Index { get; set; }
        public string? RelativePath { get; set; }
        public string? PrimaryType { get; set; }
        public string? Directory { get; set; }
        public string? Status { get; set; }
        public string? FinishedAt { get; set; }
    }
}

[UsedImplicitly(ImplicitUseTargetFlags.WithMembers)]
internal sealed record PolishManifestEntry(
    string RelativePath,
    string PrimaryType,
    string? PlanPath,
    int Renames,
    int Comments,
    string Model,
    string Run,
    string VerifiedAt);

[UsedImplicitly(ImplicitUseTargetFlags.WithMembers)]
internal sealed record PolishManifestDocument(
    int SchemaVersion,
    string Assembly,
    int Count,
    int WithEditsCount,
    List<PolishManifestEntry> Files);

[UsedImplicitly(ImplicitUseTargetFlags.WithMembers)]
internal sealed record PolishExportSummary(
    int ExportedCount,
    int PlansWritten,
    int EmptyPlansCount,
    int RemovedStaleFiles,
    string PlansDirectory,
    string ManifestPath);
