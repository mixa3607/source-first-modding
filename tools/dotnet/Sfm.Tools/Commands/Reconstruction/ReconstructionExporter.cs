using JetBrains.Annotations;
using Microsoft.Extensions.Logging;
using Sfm.Tools.Services;
using Sfm.Tools.Services.Reconstruction;
using Sfm.Tools.Services.Roslyn;
using Sfm.Common.Services.Serialization;

namespace Sfm.Tools.Commands.Reconstruction;

internal sealed class ReconstructionExporter(
    ReconstructConfigResolver configResolver,
    SerializationService serializer,
    ILogger<ReconstructionExporter> logger)
{
    private readonly ReconstructConfigResolver _configResolver = configResolver;
    private readonly SerializationService _serializer = serializer;
    private readonly ILogger<ReconstructionExporter> _logger = logger;

    public ExportSummary Export(
        string repoRoot,
        string runsDir,
        string outputDir,
        string assembly = "Assembly-CSharp")
    {
        var config = _configResolver.LoadConfig(repoRoot);
        var scriptingBackend = _configResolver.ResolveScriptingBackend(config);
        var langVersion = _configResolver.ResolveLanguageVersion(config);
        var decompiledRoot = _configResolver.ResolveDecompiledRoot(config, repoRoot, scriptingBackend);
        var baselineDir = Path.GetFullPath(Path.Combine(decompiledRoot, assembly));
        if (!Directory.Exists(baselineDir))
        {
            throw new DirectoryNotFoundException(
                $"Baseline decompiled {assembly} directory not found at '{baselineDir}'. Run extracted/decompiled-cs/extract.sh first.");
        }

        var latestByType = RunExportHelper.CollectLatestPassed<RunTaskJson>(
            runsDir,
            assembly,
            taskKindLabel: "reconstruction",
            requiredArtifactFileName: "Candidate.cs",
            _serializer,
            getStatus: t => t.Status,
            getKey: t => t.FullType,
            resolveTaskDir: ResolveTaskDirectory);

        var fullOutputDir = Path.GetFullPath(outputDir);
        var overridesDir = Path.Combine(fullOutputDir, "overrides", assembly);
        Directory.CreateDirectory(overridesDir);

        var writtenFiles = new HashSet<string>(StringComparer.Ordinal);
        var manifestEntries = new List<ManifestEntry>(latestByType.Count);

        var attrPath = RunExportHelper.WriteArtifact(
            overridesDir,
            ReconstructionAttributeStamper.AttributeFileName,
            ReconstructionAttributeStamper.AttributeSource + "\n");
        writtenFiles.Add(attrPath);

        foreach (var candidate in latestByType.Values.OrderBy(c => c.Key, StringComparer.Ordinal))
        {
            var notes = (candidate.Task.Notes ?? [])
                .Where(n => !string.IsNullOrWhiteSpace(n.Message))
                .Select(n => new ManifestNote(n.Category ?? n.Kind ?? "note", n.Message!.Trim()))
                .ToList();

            var relativePath = ResolveRelativePath(baselineDir, candidate.Key);
            var source = File.ReadAllText(candidate.ArtifactPath);
            var stamped = ReconstructionAttributeStamper.StampAttribute(
                source, candidate.Key, candidate.Model, candidate.RunId, notes.Count, langVersion);

            var destPath = RunExportHelper.WriteArtifact(overridesDir, relativePath, stamped);
            writtenFiles.Add(destPath);

            manifestEntries.Add(new ManifestEntry(
                candidate.Key,
                relativePath,
                candidate.Model,
                candidate.RunId,
                candidate.VerifiedAt,
                notes));
        }

        var removedStale = RunExportHelper.RemoveStaleFiles(overridesDir, "*.cs", writtenFiles);
        var manifest = new ManifestDocument(1, assembly, manifestEntries.Count, manifestEntries);
        var manifestPath = RunExportHelper.WriteManifest(fullOutputDir, assembly, manifest, _serializer);

        _logger.LogInformation(
            "Exported {Count} reconstructed classes to {OverridesDir} (removed {Stale} stale files)",
            manifestEntries.Count,
            overridesDir,
            removedStale);

        return new ExportSummary(manifestEntries.Count, manifestEntries.Count(e => e.Notes.Count > 0), removedStale,
            overridesDir, manifestPath);
    }

    private static string ResolveTaskDirectory(string runPath, RunTaskJson task) =>
        RunExportHelper.ResolveTaskDirectory(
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
        var relative = TypeNameHelper.StripGenericArgs(fullType).Replace('.', '/') + ".cs";
        var fullBaseline = Path.Combine(baselineDir, relative);
        if (!File.Exists(fullBaseline))
            throw new FileNotFoundException($"Baseline C# file not found for type '{fullType}': '{relative}'.", fullBaseline);
        return relative;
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
