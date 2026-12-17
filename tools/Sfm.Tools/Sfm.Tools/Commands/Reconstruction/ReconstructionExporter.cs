using JetBrains.Annotations;
using Microsoft.Extensions.Logging;
using Sfm.Tools.Services;
using Sfm.Tools.Services.Reconstruction;
using Sfm.Tools.Services.Roslyn;
using Sfm.Tools.Services.Serialization;

namespace Sfm.Tools.Commands.Reconstruction;

internal sealed class ReconstructionExporter(
    ReconstructConfigResolver configResolver,
    ISerializationService serializer,
    ILogger<ReconstructionExporter> logger)
{
    private readonly ReconstructConfigResolver _configResolver = configResolver;
    private readonly ISerializationService _serializer = serializer;
    private readonly ILogger<ReconstructionExporter> _logger = logger;

    public ExportSummary Export(
        string repoRoot,
        string runsDir,
        string outputDir,
        string assembly = "Assembly-CSharp")
    {
        var config = _configResolver.LoadConfig(repoRoot);
        var scriptingBackend = _configResolver.ResolveScriptingBackend(config);
        var decompiledRoot = _configResolver.ResolveDecompiledRoot(config, repoRoot, scriptingBackend);
        var baselineDir = Path.GetFullPath(Path.Combine(decompiledRoot, assembly));
        if (!Directory.Exists(baselineDir))
        {
            throw new DirectoryNotFoundException(
                $"Baseline decompiled {assembly} directory not found at '{baselineDir}'. Run extracted/decompiled-cs/extract.sh first.");
        }

        var fullRunsDir = Path.GetFullPath(runsDir);
        if (!Directory.Exists(fullRunsDir))
            throw new DirectoryNotFoundException($"Runs directory not found at '{fullRunsDir}'.");

        var latestByType = CollectLatestPassed(fullRunsDir, assembly);
        if (latestByType.Count == 0)
            throw new InvalidDataException($"No passed reconstruction tasks for '{assembly}' found in '{fullRunsDir}'.");

        var fullOutputDir = Path.GetFullPath(outputDir);
        var overridesDir = Path.Combine(fullOutputDir, "overrides", assembly);
        Directory.CreateDirectory(overridesDir);

        var writtenFiles = new HashSet<string>(StringComparer.Ordinal);
        var manifestEntries = new List<ManifestEntry>(latestByType.Count);

        var attrPath = Path.GetFullPath(Path.Combine(overridesDir, ReconstructionAttributeStamper.AttributeFileName));
        PathSafety.EnsureNoSymlinks(overridesDir, attrPath);
        File.WriteAllText(attrPath, ReconstructionAttributeStamper.AttributeSource + "\n", RunExportHelper.Utf8NoBom);
        writtenFiles.Add(attrPath);

        foreach (var candidate in latestByType.Values.OrderBy(c => c.FullType, StringComparer.Ordinal))
        {
            var relativePath = ResolveRelativePath(baselineDir, candidate.FullType);
            var source = File.ReadAllText(candidate.CandidatePath);
            var stamped = ReconstructionAttributeStamper.StampAttribute(
                source, candidate.FullType, candidate.Model, candidate.RunId, candidate.Notes.Count);

            var destPath = Path.GetFullPath(Path.Combine(overridesDir, relativePath));
            if (!PathSafety.IsWithinRoot(overridesDir, destPath))
                throw new InvalidDataException($"Resolved destination escapes overrides directory: '{destPath}'.");
            PathSafety.EnsureNoSymlinks(overridesDir, destPath);

            Directory.CreateDirectory(Path.GetDirectoryName(destPath)!);
            File.WriteAllText(destPath, stamped, RunExportHelper.Utf8NoBom);
            writtenFiles.Add(destPath);

            manifestEntries.Add(new ManifestEntry(
                candidate.FullType,
                relativePath.Replace('\\', '/'),
                candidate.Model,
                candidate.RunId,
                candidate.VerifiedAt,
                candidate.Notes));
        }

        var removedStale = RunExportHelper.RemoveStaleFiles(overridesDir, "*.cs", writtenFiles);
        var manifest = new ManifestDocument(1, assembly, manifestEntries.Count, manifestEntries);
        var manifestsDir = Path.Combine(fullOutputDir, "manifests");
        Directory.CreateDirectory(manifestsDir);
        var manifestPath = Path.Combine(manifestsDir, $"{assembly}.json");
        PathSafety.EnsureNoSymlinks(manifestsDir, manifestPath);
        File.WriteAllText(
            manifestPath,
            _serializer.Serialize(manifest) + "\n",
            RunExportHelper.Utf8NoBom);

        _logger.LogInformation(
            "Exported {Count} reconstructed classes to {OverridesDir} (removed {Stale} stale files)",
            manifestEntries.Count,
            overridesDir,
            removedStale);

        return new ExportSummary(manifestEntries.Count, manifestEntries.Count(e => e.Notes.Count > 0), removedStale,
            overridesDir, manifestPath);
    }

    private Dictionary<string, SelectedCandidate> CollectLatestPassed(
        string runsDir,
        string assembly)
    {
        var selected = new Dictionary<string, SelectedCandidate>(StringComparer.Ordinal);

        foreach (var (runPath, summary) in RunExportHelper.EnumerateMatchingRuns<RunSummaryJson>(
                     runsDir, assembly, _serializer, s => s.Assembly, s => s.Tasks is not null))
        {
            var runId = summary.BatchId ?? Path.GetFileName(runPath);
            var verifiedAt = summary.FinishedAt ?? summary.StartedAt
                ?? throw new InvalidDataException($"Reconstruction run '{runId}' is missing finishedAt/startedAt timestamp.");
            var model = summary.Model ?? "unknown";

            foreach (var task in summary.Tasks!)
            {
                if (string.IsNullOrEmpty(task.FullType))
                    continue;

                if (!string.Equals(task.Status, "passed", StringComparison.Ordinal))
                    continue;

                var taskDir = ResolveTaskDirectory(runPath, task);
                var candidatePath = Path.Combine(taskDir, "Candidate.cs");
                if (!File.Exists(candidatePath))
                    throw new FileNotFoundException($"Missing Candidate.cs for '{task.FullType}' in run '{runId}'.", candidatePath);

                var notes = (task.Notes ?? [])
                    .Where(n => !string.IsNullOrWhiteSpace(n.Message))
                    .Select(n => new ManifestNote(n.Category ?? n.Kind ?? "note", n.Message!.Trim()))
                    .ToList();

                if (!selected.TryGetValue(task.FullType, out var prev) ||
                    string.CompareOrdinal(verifiedAt, prev.VerifiedAt) >= 0)
                {
                    selected[task.FullType] = new SelectedCandidate(
                        task.FullType, runId, verifiedAt, model, candidatePath, notes);
                }
            }
        }

        return selected;
    }

    private static string ResolveTaskDirectory(string runPath, RunTaskJson task) =>
        RunExportHelper.ResolveTaskDirectoryWithinRun(
            runPath,
            task.Directory,
            () =>
            {
                var prefix = $"{task.Index + 1:D2}-{task.FullType}";
                var direct = Path.Combine(runPath, prefix);
                if (Directory.Exists(direct))
                    return direct;

                return Directory.EnumerateDirectories(runPath)
                    .FirstOrDefault(d => Path.GetFileName(d).EndsWith($"-{task.FullType}", StringComparison.Ordinal));
            },
            task.FullType ?? $"task#{task.Index}");

    private static string ResolveRelativePath(string baselineDir, string fullType)
    {
        var relative = TypeNameHelper.StripGenericArgs(fullType).Replace('.', Path.DirectorySeparatorChar) + ".cs";
        var fullBaseline = Path.GetFullPath(Path.Combine(baselineDir, relative));
        if (!PathSafety.IsWithinRoot(baselineDir, fullBaseline))
            throw new InvalidDataException($"Type '{fullType}' resolves outside baseline directory.");
        if (!File.Exists(fullBaseline))
            throw new FileNotFoundException($"Baseline C# file not found for type '{fullType}': '{relative}'.", fullBaseline);
        return relative;
    }

    private sealed record SelectedCandidate(
        string FullType,
        string RunId,
        string VerifiedAt,
        string Model,
        string CandidatePath,
        List<ManifestNote> Notes);

    [UsedImplicitly(ImplicitUseTargetFlags.WithMembers)]
    private sealed class RunSummaryJson
    {
        public string? BatchId { get; set; }
        public string? Assembly { get; set; }
        public string? StartedAt { get; set; }
        public string? FinishedAt { get; set; }
        public string? Model { get; set; }
        public List<RunTaskJson>? Tasks { get; set; }
    }

    [UsedImplicitly(ImplicitUseTargetFlags.WithMembers)]
    private sealed class RunTaskJson
    {
        public int Index { get; set; }
        public string? FullType { get; set; }
        public string? Directory { get; set; }
        public string? Status { get; set; }
        public List<RunNoteJson>? Notes { get; set; }
    }

    [UsedImplicitly(ImplicitUseTargetFlags.WithMembers)]
    private sealed class RunNoteJson
    {
        public string? Category { get; set; }
        public string? Kind { get; set; }
        public string? Message { get; set; }
    }
}

[UsedImplicitly(ImplicitUseTargetFlags.WithMembers)]
internal sealed record ManifestNote(string Category, string Message);

[UsedImplicitly(ImplicitUseTargetFlags.WithMembers)]
internal sealed record ManifestEntry(
    string FullType,
    string Path,
    string Model,
    string Run,
    string VerifiedAt,
    List<ManifestNote> Notes);

[UsedImplicitly(ImplicitUseTargetFlags.WithMembers)]
internal sealed record ManifestDocument(
    int SchemaVersion,
    string Assembly,
    int Count,
    List<ManifestEntry> Classes);

[UsedImplicitly(ImplicitUseTargetFlags.WithMembers)]
internal sealed record ExportSummary(
    int ExportedCount,
    int ClassesWithNotes,
    int RemovedStaleFiles,
    string OverridesDirectory,
    string ManifestPath);
