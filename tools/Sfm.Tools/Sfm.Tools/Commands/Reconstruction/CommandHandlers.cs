using Microsoft.Extensions.Logging;
using Sfm.Tools.Commands.Reconstruction.Verification;
using Sfm.Tools.Services;
using Sfm.Tools.Services.Serialization;

namespace Sfm.Tools.Commands.Reconstruction;

internal sealed class CommandHandlers(
    IRepoManager repos,
    ICommandFileManager files,
    ISerializationService serializer,
    CandidateVerifier verifier,
    ReconstructionExporter exporter,
    ILogger<CommandHandlers> logger)
{
    private readonly IRepoManager _repos = repos;
    private readonly ICommandFileManager _files = files;
    private readonly ISerializationService _serializer = serializer;
    private readonly CandidateVerifier _verifier = verifier;
    private readonly ReconstructionExporter _exporter = exporter;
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
            var report = _verifier.Check(
                repoRoot, fullType, source, facts, extra, assembly,
                backendOverride: backend,
                managedDirOverride: managedDir?.FullName);
            _files.Write(_serializer.Serialize(report, SerializationFormat.Json), "-");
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
            var summary = MonoMetadataIndexBuilder.Build(managedDir.FullName, assembly, output.FullName, _logger);
            _files.Write(_serializer.Serialize(summary, SerializationFormat.Json), "-");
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
            var report = MonoIlDisassembler.Inspect(
                managedDir.FullName, assembly, fullType, targets, raw, instructionOffset, instructionLimit);
            _files.Write(_serializer.Serialize(report, SerializationFormat.Json), "-");
            return 0;
        }
        catch (Exception error)
        {
            _logger.LogError("Mono CIL inspection failed: {Error}", error.Message);
            return 2;
        }
    }

    public int ExportDataset(DirectoryInfo? runsDir, DirectoryInfo? outputDir, string[] verifyOverrides,
        DirectoryInfo? root, string assembly = "Assembly-CSharp")
    {
        try
        {
            var repoRoot = _repos.GetRepoRoot(root?.FullName ?? Environment.CurrentDirectory);
            var resolvedRuns = runsDir?.FullName ?? Path.Combine(repoRoot, "tools", "deno", "class-reconstruct", "runs");
            var resolvedOutput = outputDir?.FullName ?? Path.Combine(repoRoot, "extracted", "reconstructed-cs");

            var overrides = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var raw in verifyOverrides)
            {
                var eq = raw.IndexOf('=');
                if (eq <= 0 || eq == raw.Length - 1)
                    throw new InvalidDataException($"Invalid --verify-override value '{raw}'; expected '<FullType>=<RunId>'.");
                overrides[raw[..eq]] = raw[(eq + 1)..];
            }

            var summary = _exporter.Export(repoRoot, resolvedRuns, resolvedOutput, overrides, assembly);
            _files.Write(_serializer.Serialize(summary, SerializationFormat.Json), "-");
            return 0;
        }
        catch (Exception error)
        {
            _logger.LogError("Reconstruction export failed: {Error}", error.Message);
            return 2;
        }
    }
}
