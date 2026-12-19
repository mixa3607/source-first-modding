using Microsoft.Extensions.Logging;
using Sfm.Common.Services;
using Sfm.Tools.Services.Il2Cpp;
using Sfm.Tools.Services.Mono;
using Sfm.Tools.Services.Reconstruction;
using Sfm.Common.Services.Serialization;
using Sfm.Common.CommandLine;

namespace Sfm.Tools.Commands.Reconstruction;

internal sealed class CommandHandlers(
    IRepoManager repos,
    ICommandFileManager files,
    ISerializationService serializer,
    ReconstructionCheckService checkService,
    ReconstructionExporter exporter,
    ReconstructionTriageService triage,
    IIl2CppMetadataIndexBuilder il2CppIndexBuilder,
    IMonoMetadataIndexBuilder monoIndexBuilder,
    IMonoIlDisassembler monoIlDisassembler,
    IGameAssemblyPeInspector peInspector,
    ICsprojRetargeter csprojRetargeter,
    ILogger<CommandHandlers> logger)
{
    private readonly IRepoManager _repos = repos;
    private readonly ICommandFileManager _files = files;
    private readonly ISerializationService _serializer = serializer;
    private readonly ReconstructionCheckService _checkService = checkService;
    private readonly ReconstructionExporter _exporter = exporter;
    private readonly ReconstructionTriageService _triage = triage;
    private readonly IIl2CppMetadataIndexBuilder _il2CppIndexBuilder = il2CppIndexBuilder;
    private readonly IMonoMetadataIndexBuilder _monoIndexBuilder = monoIndexBuilder;
    private readonly IMonoIlDisassembler _monoIlDisassembler = monoIlDisassembler;
    private readonly IGameAssemblyPeInspector _peInspector = peInspector;
    private readonly ICsprojRetargeter _csprojRetargeter = csprojRetargeter;
    private readonly ILogger<CommandHandlers> _logger = logger;

    public int CheckCandidate(FileInfo candidate, string fullType, FileInfo? nativeFacts, FileInfo? extraFacts,
        DirectoryInfo? root, string assembly = "Assembly-CSharp", string? backend = null, DirectoryInfo? managedDir = null) =>
        CommandExecution.RunJson(
            _logger,
            _files,
            _serializer,
            "Reconstruction check",
            () =>
            {
                var repoRoot = _repos.GetRepoRoot(root?.FullName ?? candidate.FullName);
                var facts = nativeFacts is not null
                    ? _serializer.Deserialize<NativeFacts?>(
                        _files.ReadString(nativeFacts.FullName), SerializationFormat.Json)
                    : null;
                var extra = extraFacts is not null
                    ? _serializer.Deserialize<ExtraNativeFacts?>(
                        _files.ReadString(extraFacts.FullName), SerializationFormat.Json)
                    : null;
                var source = _files.ReadString(candidate.FullName);
                return _checkService.Check(
                    repoRoot, fullType, source, facts, extra, assembly,
                    backendOverride: backend,
                    managedDirOverride: managedDir?.FullName);
            },
            report => report.Passed ? 0 : 1);

    public int BuildIl2CppIndex(DirectoryInfo inputDir, FileInfo? output) =>
        CommandExecution.RunJson(
            _logger,
            _files,
            _serializer,
            "IL2CPP metadata index build",
            () => _il2CppIndexBuilder.Build(inputDir.FullName, output?.FullName));

    public int BuildMonoIndex(DirectoryInfo managedDir, FileInfo output, string assembly = "Assembly-CSharp") =>
        CommandExecution.RunJson(
            _logger,
            _files,
            _serializer,
            "Mono metadata index build",
            () => _monoIndexBuilder.Build(managedDir.FullName, assembly, output.FullName));

    public int InspectMonoIl(
        DirectoryInfo managedDir,
        string fullType,
        string[] targets,
        bool raw,
        int instructionOffset,
        int instructionLimit,
        string assembly = "Assembly-CSharp") =>
        CommandExecution.RunJson(
            _logger,
            _files,
            _serializer,
            "Mono CIL inspection",
            () => _monoIlDisassembler.Inspect(
                managedDir.FullName, assembly, fullType, targets, raw, instructionOffset, instructionLimit));

    public int InspectPe(
        FileInfo gameAssembly,
        string[] funcletAddresses,
        string[] constantSpecs) =>
        CommandExecution.RunJson(
            _logger,
            _files,
            _serializer,
            "PE image inspection",
            () => _peInspector.Inspect(gameAssembly.FullName, funcletAddresses, constantSpecs));

    public int RetargetCsproj(
        FileInfo project,
        DirectoryInfo refDir,
        string? assembly,
        DirectoryInfo? hintBaseDir,
        string targetFramework) =>
        CommandExecution.RunJson(
            _logger,
            _files,
            _serializer,
            "Project retargeting",
            () => _csprojRetargeter.Retarget(
                project.FullName,
                refDir.FullName,
                assembly,
                hintBaseDir?.FullName,
                targetFramework));

    public int ExportDataset(DirectoryInfo? runsDir, DirectoryInfo? outputDir,
        DirectoryInfo? root, string assembly = "Assembly-CSharp") =>
        CommandExecution.RunJson(
            _logger,
            _files,
            _serializer,
            "Reconstruction export",
            () =>
            {
                var repoRoot = _repos.GetRepoRoot(root?.FullName);
                var resolvedRuns = runsDir?.FullName ?? Path.Combine(repoRoot, "tools", "deno", "class-reconstruct", "runs");
                var resolvedOutput = outputDir?.FullName ?? Path.Combine(repoRoot, "extracted", "reconstructed-cs");
                return _exporter.Export(repoRoot, resolvedRuns, resolvedOutput, assembly);
            });

    public int TriageAssembly(
        string assembly,
        FileInfo? project,
        FileInfo? recoveryReport,
        bool includeClean,
        bool includeNonReconstructable,
        int? top,
        DirectoryInfo? root) =>
        CommandExecution.RunJson(
            _logger,
            _files,
            _serializer,
            "Reconstruction triage",
            () =>
            {
                var repoRoot = _repos.GetRepoRoot(root?.FullName ?? project?.FullName);
                return _triage.Triage(
                    repoRoot,
                    assembly,
                    project?.FullName,
                    recoveryReport?.FullName,
                    includeClean,
                    includeNonReconstructable,
                    top);
            });
}
