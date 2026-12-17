using Microsoft.Extensions.Logging;
using Sfm.Tools.Services;
using Sfm.Tools.Services.Il2Cpp;
using Sfm.Tools.Services.Mono;
using Sfm.Tools.Services.Serialization;

namespace Sfm.Tools.Commands.Reconstruction;

internal sealed class CommandHandlers(
    IRepoManager repos,
    ICommandFileManager files,
    ISerializationService serializer,
    ReconstructionCheckService checkService,
    ReconstructionExporter exporter,
    ReconstructionTriageService triage,
    IMonoMetadataIndexBuilder monoIndexBuilder,
    IMonoIlDisassembler monoIlDisassembler,
    ILogger<CommandHandlers> logger)
{
    private readonly IRepoManager _repos = repos;
    private readonly ICommandFileManager _files = files;
    private readonly ISerializationService _serializer = serializer;
    private readonly ReconstructionCheckService _checkService = checkService;
    private readonly ReconstructionExporter _exporter = exporter;
    private readonly ReconstructionTriageService _triage = triage;
    private readonly IMonoMetadataIndexBuilder _monoIndexBuilder = monoIndexBuilder;
    private readonly IMonoIlDisassembler _monoIlDisassembler = monoIlDisassembler;
    private readonly ILogger<CommandHandlers> _logger = logger;

    public int CheckCandidate(FileInfo candidate, string fullType, FileInfo? nativeFacts, FileInfo? extraFacts,
        DirectoryInfo? root, string assembly = "Assembly-CSharp", string? backend = null, DirectoryInfo? managedDir = null)
    {
        try
        {
            var repoRoot = _repos.GetRepoRoot(root?.FullName ?? candidate.DirectoryName!);
            var facts = nativeFacts is not null
                ? _serializer.Deserialize<NativeFacts?>(
                    _files.ReadString(nativeFacts.FullName), SerializationFormat.Json)
                : null;
            var extra = extraFacts is not null
                ? _serializer.Deserialize<ExtraNativeFacts?>(
                    _files.ReadString(extraFacts.FullName), SerializationFormat.Json)
                : null;
            var source = _files.ReadString(candidate.FullName);
            var report = _checkService.Check(
                repoRoot, fullType, source, facts, extra, assembly,
                backendOverride: backend,
                managedDirOverride: managedDir?.FullName);
            _files.Write(_serializer.Serialize(report), "-");
            return report.Passed ? 0 : 1;
        }
        catch (Exception error)
        {
            _logger.LogError("Reconstruction check could not complete: {Error}", error.Message);
            return 2;
        }
    }

    public int BuildMonoIndex(DirectoryInfo managedDir, FileInfo output, string assembly = "Assembly-CSharp")
    {
        try
        {
            var summary = _monoIndexBuilder.Build(managedDir.FullName, assembly, output.FullName);
            _files.Write(_serializer.Serialize(summary), "-");
            return 0;
        }
        catch (Exception error)
        {
            _logger.LogError("Mono metadata index build failed: {Error}", error.Message);
            return 2;
        }
    }

    public int InspectMonoIl(
        DirectoryInfo managedDir,
        string fullType,
        string[] targets,
        bool raw,
        int instructionOffset,
        int instructionLimit,
        string assembly = "Assembly-CSharp")
    {
        try
        {
            var report = _monoIlDisassembler.Inspect(
                managedDir.FullName, assembly, fullType, targets, raw, instructionOffset, instructionLimit);
            _files.Write(_serializer.Serialize(report), "-");
            return 0;
        }
        catch (Exception error)
        {
            _logger.LogError("Mono CIL inspection failed: {Error}", error.Message);
            return 2;
        }
    }

    public int ExportDataset(DirectoryInfo? runsDir, DirectoryInfo? outputDir,
        DirectoryInfo? root, string assembly = "Assembly-CSharp")
    {
        try
        {
            var repoRoot = _repos.GetRepoRoot(root?.FullName ?? Environment.CurrentDirectory);
            var resolvedRuns = runsDir?.FullName ?? Path.Combine(repoRoot, "tools", "deno", "class-reconstruct", "runs");
            var resolvedOutput = outputDir?.FullName ?? Path.Combine(repoRoot, "extracted", "reconstructed-cs");

            var summary = _exporter.Export(repoRoot, resolvedRuns, resolvedOutput, assembly);
            _files.Write(_serializer.Serialize(summary), "-");
            return 0;
        }
        catch (Exception error)
        {
            _logger.LogError("Reconstruction export failed: {Error}", error.Message);
            return 2;
        }
    }

    public int TriageAssembly(
        string assembly,
        FileInfo? project,
        FileInfo? recoveryReport,
        bool includeClean,
        bool includeNonReconstructable,
        int? top,
        DirectoryInfo? root)
    {
        try
        {
            var repoRoot = _repos.GetRepoRoot(root?.FullName ?? project?.DirectoryName ?? Environment.CurrentDirectory);
            var report = _triage.Triage(
                repoRoot,
                assembly,
                project?.FullName,
                recoveryReport?.FullName,
                includeClean,
                includeNonReconstructable,
                top);
            _files.Write(_serializer.Serialize(report), "-");
            return 0;
        }
        catch (Exception error)
        {
            _logger.LogError("Reconstruction triage failed: {Error}", error.Message);
            return 2;
        }
    }
}
