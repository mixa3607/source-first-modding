using JetBrains.Annotations;
using Microsoft.Extensions.Logging;
using Sfm.Common.Services;
using Sfm.Common.Services.Serialization;
using Sfm.Tools.Services;
using Sfm.Tools.Services.Polish;

namespace Sfm.Tools.Commands.Polish;

internal sealed class PolishRunExporter(SerializationService serializer, ILogger<PolishRunExporter> logger)
{
    private readonly SerializationService _serializer = serializer;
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

        var plansDir = Path.Combine(Path.GetFullPath(outputDir), "plans", assembly);
        var staleRoot = Path.Combine(Path.GetFullPath(outputDir), "stale");
        var staleDir = Path.Combine(staleRoot, assembly);
        Directory.CreateDirectory(plansDir);

        var plansWritten = 0;
        var emptyPlansCount = 0;

        foreach (var item in latestByFile.Values.OrderBy(c => c.Key, StringComparer.Ordinal))
        {
            var plan = _serializer.DeserializeJson<PolishPlan?>(File.ReadAllText(item.ArtifactPath))
                       ?? throw new InvalidDataException($"Polish plan '{item.ArtifactPath}' deserialized to null.");
            var relPlan = item.Key + ".json";

            if (plan.Renames.Count > 0 || plan.Comments.Count > 0)
            {
                RunExportHelper.WriteArtifact(plansDir, relPlan, _serializer.Serialize(plan) + "\n");
                plansWritten++;
            }
            else
            {
                var clearedPath = Path.Combine(plansDir, relPlan.Replace('/', Path.DirectorySeparatorChar));
                if (File.Exists(clearedPath))
                    File.Delete(clearedPath);
                emptyPlansCount++;
            }

            var staleFile = Path.Combine(staleDir, relPlan.Replace('/', Path.DirectorySeparatorChar));
            if (File.Exists(staleFile))
                File.Delete(staleFile);
        }

        FileOps.PruneEmptyDirectories(plansDir);
        if (Directory.Exists(staleRoot))
            FileOps.PruneEmptyDirectories(staleRoot);

        _logger.LogInformation(
            "Exported {Count} polish results ({Plans} plans written, {Empty} empty plans) to {PlansDir}",
            latestByFile.Count,
            plansWritten,
            emptyPlansCount,
            plansDir);

        return new PolishExportSummary(
            ExportedCount: latestByFile.Count,
            PlansWritten: plansWritten,
            EmptyPlansCount: emptyPlansCount,
            PlansDirectory: plansDir);
    }

    private static string NormalizeRelativeCsPath(string rawPath)
    {
        var normalized = rawPath.Replace('\\', '/').Trim().TrimStart('/');
        if (!normalized.EndsWith(".cs", StringComparison.Ordinal))
            throw new InvalidDataException($"Polish summary entry is not a .cs file: '{rawPath}'.");

        return normalized;
    }

    private static string ResolveTaskDirectory(string runPath, PolishRunTaskJson task) =>
        RunExportHelper.ResolveTaskDirectory(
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
        public string? Directory { get; set; }
        public string? Status { get; set; }
        public string? FinishedAt { get; set; }
    }
}

[UsedImplicitly(ImplicitUseTargetFlags.WithMembers)]
internal sealed record PolishExportSummary(
    int ExportedCount,
    int PlansWritten,
    int EmptyPlansCount,
    string PlansDirectory);
