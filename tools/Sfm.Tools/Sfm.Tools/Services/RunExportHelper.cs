using System.Text;
using System.Text.Json;

namespace Sfm.Tools.Services;

internal static class RunExportHelper
{
    public static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    public static readonly JsonSerializerOptions WriteJsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
    };

    public static IEnumerable<(string RunPath, TSummary Summary)> EnumerateMatchingRuns<TSummary>(
        string runsDir,
        string assembly,
        JsonSerializerOptions readOptions,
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

            var summary = JsonSerializer.Deserialize<TSummary>(File.ReadAllText(summaryPath), readOptions);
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
            var trimmed = reportedDirectory.Trim();
            if (Path.IsPathRooted(trimmed))
            {
                throw new InvalidDataException(
                    $"Task directory '{reportedDirectory}' for '{taskLabel}' must be relative to '{fullRunPath}'.");
            }

            var combined = Path.GetFullPath(Path.Combine(fullRunPath, trimmed));
            if (!PathSafety.IsWithinRoot(fullRunPath, combined))
            {
                throw new InvalidDataException(
                    $"Task directory '{reportedDirectory}' for '{taskLabel}' escapes run directory '{fullRunPath}'.");
            }

            PathSafety.EnsureNoSymlinks(fullRunPath, combined);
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

        foreach (var dir in Directory.EnumerateDirectories(fullRoot, "*", SearchOption.AllDirectories)
                     .OrderByDescending(d => d.Length))
        {
            if (!Directory.EnumerateFileSystemEntries(dir).Any())
                Directory.Delete(dir);
        }

        return removed;
    }
}
