using Sfm.Tools.Services.Serialization;

namespace Sfm.Tools.Services;

internal static class RunExportHelper
{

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
}
