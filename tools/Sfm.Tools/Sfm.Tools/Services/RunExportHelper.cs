using Sfm.Common.Services;
using System.Globalization;
using JetBrains.Annotations;
using Sfm.Common.Services.Serialization;

namespace Sfm.Tools.Services;

[UsedImplicitly(ImplicitUseTargetFlags.WithMembers)]
internal sealed record RunBatchSummaryJson<TTask>(
    string? BatchId,
    string? Assembly,
    string? StartedAt,
    string? FinishedAt,
    string? Model,
    List<TTask>? Tasks);

internal sealed record SelectedRunTask<TTask>(
    TTask Task,
    string Key,
    string RunId,
    string VerifiedAt,
    string Model,
    string ArtifactPath);

internal static class RunExportHelper
{
    public static Dictionary<string, SelectedRunTask<TTask>> CollectLatestPassed<TTask>(
        string runsDir,
        string assembly,
        string taskKindLabel,
        string requiredArtifactFileName,
        ISerializationService serializer,
        Func<TTask, string?> getStatus,
        Func<TTask, string?> getKey,
        Func<string, TTask, string> resolveTaskDir,
        Func<TTask, string?>? getTaskFinishedAt = null)
    {
        var fullRunsDir = Path.GetFullPath(runsDir);
        if (!Directory.Exists(fullRunsDir))
            throw new DirectoryNotFoundException($"Runs directory not found at '{fullRunsDir}'.");

        var selected = new Dictionary<string, SelectedRunTask<TTask>>(StringComparer.Ordinal);

        foreach (var (runPath, summary) in EnumerateMatchingRuns<RunBatchSummaryJson<TTask>>(
                     fullRunsDir, assembly, serializer, s => s.Assembly, s => s.Tasks is not null))
        {
            var runId = summary.BatchId ?? Path.GetFileName(runPath);
            var fallbackVerifiedAt = summary.FinishedAt ?? summary.StartedAt;
            var model = summary.Model ?? "unknown";

            foreach (var task in summary.Tasks!)
            {
                if (!string.Equals(getStatus(task), "passed", StringComparison.Ordinal))
                    continue;

                var key = getKey(task);
                if (string.IsNullOrWhiteSpace(key))
                    continue;

                var taskDir = resolveTaskDir(runPath, task);
                var artifactPath = Path.Combine(taskDir, requiredArtifactFileName);
                if (!File.Exists(artifactPath))
                {
                    throw new FileNotFoundException(
                        $"Missing {requiredArtifactFileName} for '{key}' in run '{runId}'.", artifactPath);
                }

                var verifiedAt = getTaskFinishedAt?.Invoke(task) ?? fallbackVerifiedAt
                    ?? throw new InvalidDataException(
                        $"{taskKindLabel} run '{runId}' is missing finishedAt/startedAt timestamp.");

                if (!selected.TryGetValue(key, out var prev) ||
                    CompareTimestamps(verifiedAt, prev.VerifiedAt) >= 0)
                {
                    selected[key] = new SelectedRunTask<TTask>(task, key, runId, verifiedAt, model, artifactPath);
                }
            }
        }

        if (selected.Count == 0)
            throw new InvalidDataException($"No passed {taskKindLabel} tasks for '{assembly}' found in '{fullRunsDir}'.");

        return selected;
    }

    public static string WriteArtifactWithin(string rootDir, string relativePath, string content)
    {
        var destPath = PathSafety.ResolveWithin(rootDir, relativePath, checkSymlinks: true);
        FileOps.WriteAllTextUtf8(destPath, content);
        return destPath;
    }

    public static string WriteManifest(
        string outputDir,
        string assembly,
        object manifest,
        ISerializationService serializer)
    {
        var manifestsDir = Path.Combine(outputDir, "manifests");
        Directory.CreateDirectory(manifestsDir);
        return WriteArtifactWithin(manifestsDir, $"{assembly}.json", serializer.Serialize(manifest) + "\n");
    }

    public static IEnumerable<(string RunPath, TSummary Summary)> EnumerateMatchingRuns<TSummary>(
        string runsDir,
        string assembly,
        ISerializationService serializer,
        Func<TSummary, string?> getAssembly,
        Func<TSummary, bool> hasTasks)
        where TSummary : class
    {
        foreach (var runPath in Directory.EnumerateDirectories(runsDir)
                     .OrderBy(Path.GetFileName, StringComparer.Ordinal))
        {
            var summaryPath = Path.Combine(runPath, "summary.json");
            if (!File.Exists(summaryPath))
                continue;

            var summary = serializer.Deserialize<TSummary?>(File.ReadAllText(summaryPath), SerializationFormat.Json);
            if (summary is null || !hasTasks(summary))
                continue;

            var rawAssembly = getAssembly(summary);
            var runAssembly = string.IsNullOrWhiteSpace(rawAssembly) ? "Assembly-CSharp" : rawAssembly;
            if (!string.Equals(runAssembly, assembly, StringComparison.OrdinalIgnoreCase))
                continue;

            yield return (runPath, summary);
        }
    }

    public static string ResolveTaskDirectoryWithinRun(
        string runPath,
        string? reportedDirectory,
        Func<string?> fallbackFinder,
        string taskLabel)
    {
        var fullRunPath = Path.GetFullPath(runPath);

        if (!string.IsNullOrWhiteSpace(reportedDirectory))
        {
            var combined = PathSafety.ResolveWithin(fullRunPath, reportedDirectory, checkSymlinks: true);
            if (Directory.Exists(combined))
                return combined;
        }

        var fallback = fallbackFinder();
        if (fallback is not null)
        {
            var fullFallback = Path.GetFullPath(fallback);
            if (!PathSafety.IsWithinRoot(fullRunPath, fullFallback))
            {
                throw new InvalidDataException(
                    $"Fallback task directory '{fullFallback}' for '{taskLabel}' escapes run directory '{fullRunPath}'.");
            }

            PathSafety.EnsureNoSymlinks(fullRunPath, fullFallback);
            return fullFallback;
        }

        throw new DirectoryNotFoundException($"Could not find task directory for '{taskLabel}' in '{fullRunPath}'.");
    }

    public static int RemoveStaleFiles(string rootDir, string searchPattern, IReadOnlySet<string> keep)
    {
        var fullRoot = Path.GetFullPath(rootDir);
        var removed = 0;
        foreach (var file in Directory.EnumerateFiles(fullRoot, searchPattern, SearchOption.AllDirectories))
        {
            var full = Path.GetFullPath(file);
            if (keep.Contains(full))
                continue;
            PathSafety.EnsureNoSymlinks(fullRoot, full);
            File.Delete(full);
            removed++;
        }

        FileOps.PruneEmptyDirectories(fullRoot);

        return removed;
    }

    private static int CompareTimestamps(string left, string right)
    {
        if (DateTimeOffset.TryParse(left, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var leftTs) &&
            DateTimeOffset.TryParse(right, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var rightTs))
        {
            return leftTs.CompareTo(rightTs);
        }

        return string.CompareOrdinal(left, right);
    }
}
