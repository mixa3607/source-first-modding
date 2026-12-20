using Microsoft.Extensions.Logging;
using Sfm.Common.Services;
using Sfm.Tools.Services.Il2Cpp;
using Sfm.Tools.Services.Mono;
using Sfm.Tools.Services.Reconstruction;
using Sfm.Tools.Services.Reconstruction.Verification;
using Sfm.Common.Services.Serialization;
using Sfm.Common.CommandLine;

namespace Sfm.Tools.Commands.Reconstruction;

internal sealed class CommandHandlers(
    RepoManager repos,
    CommandFileManager files,
    SerializationService serializer,
    ReconstructConfigResolver configResolver,
    CandidateVerifier verifier,
    ReconstructionExporter exporter,
    ReconstructionMigrator migrator,
    ReconstructionTriageService triage,
    Il2CppMetadataIndexBuilder il2CppIndexBuilder,
    MonoMetadataIndexBuilder monoIndexBuilder,
    MonoIlDisassembler monoIlDisassembler,
    GameAssemblyPeInspector peInspector,
    CsprojRetargeter csprojRetargeter,
    AssemblyDecompiler assemblyDecompiler,
    ILogger<CommandHandlers> logger)
{
    private readonly RepoManager _repos = repos;
    private readonly CommandFileManager _files = files;
    private readonly SerializationService _serializer = serializer;
    private readonly ReconstructConfigResolver _configResolver = configResolver;
    private readonly CandidateVerifier _verifier = verifier;
    private readonly ReconstructionExporter _exporter = exporter;
    private readonly ReconstructionMigrator _migrator = migrator;
    private readonly ReconstructionTriageService _triage = triage;
    private readonly Il2CppMetadataIndexBuilder _il2CppIndexBuilder = il2CppIndexBuilder;
    private readonly MonoMetadataIndexBuilder _monoIndexBuilder = monoIndexBuilder;
    private readonly MonoIlDisassembler _monoIlDisassembler = monoIlDisassembler;
    private readonly GameAssemblyPeInspector _peInspector = peInspector;
    private readonly CsprojRetargeter _csprojRetargeter = csprojRetargeter;
    private readonly AssemblyDecompiler _assemblyDecompiler = assemblyDecompiler;
    private readonly ILogger<CommandHandlers> _logger = logger;

    public int CheckCandidate(FileInfo candidate, string fullType, FileInfo? nativeFacts, FileInfo? extraFacts,
        DirectoryInfo? root, string assembly = "Assembly-CSharp", string? backend = null, DirectoryInfo? managedDir = null,
        string? langVersion = null) =>
        CommandExecution.RunJson(
            _logger,
            _files,
            _serializer,
            "Reconstruction check",
            () =>
            {
                var repoRoot = _repos.GetRepoRoot(root?.FullName ?? candidate.FullName);
                var facts = nativeFacts is not null
                    ? _serializer.DeserializeJson<NativeFacts?>(_files.ReadString(nativeFacts.FullName))
                    : null;
                var extra = extraFacts is not null
                    ? _serializer.DeserializeJson<ExtraNativeFacts?>(_files.ReadString(extraFacts.FullName))
                    : null;
                var source = _files.ReadString(candidate.FullName);

                var config = _configResolver.LoadConfig(repoRoot);
                var resolvedBackend = _configResolver.ResolveScriptingBackend(config, backend);
                var resolvedLangVersion = _configResolver.ResolveLanguageVersion(config, langVersion);
                var cacheDir = _configResolver.ResolveReferenceCacheDir(repoRoot);

                if (resolvedBackend == "mono")
                {
                    var resolvedManagedDir = managedDir is not null
                        ? Path.GetFullPath(managedDir.FullName)
                        : _configResolver.ResolveManagedDir(config, repoRoot);

                    return _verifier.CheckMono(new MonoVerificationOptions(
                        FullType: fullType,
                        Source: source,
                        Assembly: assembly,
                        ManagedDir: resolvedManagedDir,
                        ReferenceCacheDir: cacheDir,
                        LanguageVersion: resolvedLangVersion));
                }

                return _verifier.CheckIl2Cpp(new Il2CppVerificationOptions(
                    FullType: fullType,
                    Source: source,
                    Assembly: assembly,
                    Il2CppDatabasePath: _configResolver.ResolveIl2CppDatabasePath(config, repoRoot),
                    GameAssemblyPath: _configResolver.ResolveGameAssemblyPath(config, repoRoot),
                    Cpp2IlOutputDir: _configResolver.ResolveCpp2IlOutputDir(config, repoRoot),
                    ReferenceCacheDir: cacheDir,
                    Facts: facts,
                    ExtraFacts: extra,
                    IcfAliases: _configResolver.LoadIcfAliases(config),
                    UserAssemblies: _configResolver.LoadUserAssemblies(config, assembly),
                    LanguageVersion: resolvedLangVersion));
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
        string[] funcletAddresses) =>
        CommandExecution.RunJson(
            _logger,
            _files,
            _serializer,
            "PE image inspection",
            () => _peInspector.Inspect(gameAssembly.FullName, funcletAddresses));

    public int RetargetCsproj(
        FileInfo project,
        DirectoryInfo refDir,
        string? assembly,
        DirectoryInfo? hintBaseDir,
        bool cleanGenerated) =>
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
                cleanGenerated));

    public int DecompileAssemblies(
        DirectoryInfo inputDir,
        DirectoryInfo outputDir,
        DirectoryInfo[] referenceDirs,
        string? langVersion,
        string? targetFramework,
        bool forceLibrary,
        DirectoryInfo? hintBaseDir) =>
        CommandExecution.RunJson(
            _logger,
            _files,
            _serializer,
            "Assembly decompilation",
            () =>
            {
                var parsedLang = AssemblyDecompiler.ParseRoslynLanguageVersion(langVersion);
                var refPaths = referenceDirs.Select(d => d.FullName).ToList();
                return _assemblyDecompiler.DecompileDirectory(
                    inputDir.FullName,
                    outputDir.FullName,
                    refPaths,
                    parsedLang,
                    targetFramework,
                    forceLibrary,
                    hintBaseDir?.FullName);
            });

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

    public Task<int> MigrateOverridesAsync(
        DirectoryInfo? root,
        DirectoryInfo? datasetDir,
        string? prevVersion,
        DirectoryInfo? prevDir,
        string assembly,
        bool allAssemblies,
        bool dryRun,
        CancellationToken cancellationToken) =>
        CommandExecution.RunJsonAsync(
            _logger,
            _files,
            _serializer,
            "Reconstruction migrate",
            () =>
            {
                var repoRoot = _repos.GetRepoRoot(root?.FullName ?? datasetDir?.FullName);
                return _migrator.MigrateAsync(
                    repoRoot,
                    datasetDir?.FullName,
                    prevVersion,
                    prevDir?.FullName,
                    assembly,
                    allAssemblies,
                    dryRun,
                    cancellationToken);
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
