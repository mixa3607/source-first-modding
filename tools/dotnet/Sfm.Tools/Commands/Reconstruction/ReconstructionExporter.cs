using JetBrains.Annotations;
using Microsoft.Extensions.Logging;
using Sfm.Common.Services;
using Sfm.Common.Services.Serialization;
using Sfm.Tools.Services;
using Sfm.Tools.Services.Reconstruction;
using Sfm.Tools.Services.Roslyn;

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
        var langVersion = _configResolver.ResolveLanguageVersion(config);
        var decompiledRoot = _configResolver.ResolveDecompiledRoot(config, repoRoot);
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

        var overridesDir = Path.Combine(Path.GetFullPath(outputDir), "overrides", assembly);
        var staleRoot = Path.Combine(Path.GetFullPath(outputDir), "stale");
        var staleDir = Path.Combine(staleRoot, assembly);
        Directory.CreateDirectory(overridesDir);

        RunExportHelper.WriteArtifact(
            overridesDir,
            ReconstructionAttributeStamper.AttributeFileName,
            ReconstructionAttributeStamper.AttributeSource + "\n");

        var classesWithNotes = 0;
        foreach (var candidate in latestByType.Values.OrderBy(c => c.Key, StringComparer.Ordinal))
        {
            var noteCount = (candidate.Task.Notes ?? []).Count(n => !string.IsNullOrWhiteSpace(n.Message));
            if (noteCount > 0)
                classesWithNotes++;

            var relativePath = ResolveRelativePath(baselineDir, candidate.Key);
            var source = File.ReadAllText(candidate.ArtifactPath);
            var stamped = ReconstructionAttributeStamper.StampAttribute(
                source, candidate.Key, candidate.Model, candidate.RunId, noteCount, langVersion);

            RunExportHelper.WriteArtifact(overridesDir, relativePath, stamped);

            var staleFile = Path.Combine(staleDir, relativePath.Replace('/', Path.DirectorySeparatorChar));
            if (File.Exists(staleFile))
                File.Delete(staleFile);
        }

        if (Directory.Exists(staleRoot))
            FileOps.PruneEmptyDirectories(staleRoot);

        _logger.LogInformation(
            "Exported {Count} reconstructed classes to {OverridesDir}",
            latestByType.Count,
            overridesDir);

        return new ExportSummary(latestByType.Count, classesWithNotes, overridesDir);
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
        public string? Message { get; set; }
    }
}

[UsedImplicitly(ImplicitUseTargetFlags.WithMembers)]
internal sealed record ExportSummary(
    int ExportedCount,
    int ClassesWithNotes,
    string OverridesDirectory);
