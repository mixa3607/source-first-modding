using Microsoft.Extensions.Logging;
using Sfm.Tools.Services;
using Sfm.Tools.Services.Serialization;

namespace Sfm.Tools.Commands.Polish;

internal sealed class CommandHandlers(
    IRepoManager repos,
    ICommandFileManager files,
    ISerializationService serializer,
    PolishService service,
    PolishRunExporter exporter,
    ILogger<CommandHandlers> logger)
{
    private readonly IRepoManager _repos = repos;
    private readonly ICommandFileManager _files = files;
    private readonly ISerializationService _serializer = serializer;
    private readonly PolishService _service = service;
    private readonly PolishRunExporter _exporter = exporter;
    private readonly ILogger<CommandHandlers> _logger = logger;

    public int Scan(FileInfo project, DirectoryInfo? overridesDir, int top, bool renameObfuscatedPrivateMembers)
    {
        try
        {
            var result = _service.Scan(project.FullName, overridesDir?.FullName, top, renameObfuscatedPrivateMembers);
            _files.Write(_serializer.Serialize(result, SerializationFormat.Json), "-");
            return 0;
        }
        catch (Exception error)
        {
            _logger.LogError("Polish scan failed: {Error}", error.Message);
            return 2;
        }
    }

    public int Inspect(FileInfo project, FileInfo target, int maxIncoming, bool renameObfuscatedPrivateMembers)
    {
        try
        {
            var result = _service.Inspect(project.FullName, target.FullName, maxIncoming, renameObfuscatedPrivateMembers);
            _files.Write(_serializer.Serialize(result, SerializationFormat.Json), "-");
            return 0;
        }
        catch (Exception error)
        {
            _logger.LogError("Polish inspect failed: {Error}", error.Message);
            return 2;
        }
    }

    public int Apply(
        FileInfo project,
        FileInfo target,
        FileInfo plan,
        FileInfo? output,
        bool forbidNonPrivateParams,
        bool renameObfuscatedPrivateMembers)
    {
        try
        {
            var result = _service.Apply(
                project.FullName,
                target.FullName,
                plan.FullName,
                output?.FullName,
                forbidNonPrivateParams,
                renameObfuscatedPrivateMembers);
            _files.Write(_serializer.Serialize(result, SerializationFormat.Json), "-");
            return result.Passed ? 0 : 1;
        }
        catch (Exception error)
        {
            _logger.LogError("Polish apply failed: {Error}", error.Message);
            return 2;
        }
    }

    public int ApplyBatch(
        FileInfo project,
        DirectoryInfo plansDir,
        DirectoryInfo? outputDir,
        bool forbidNonPrivateParams,
        bool renameObfuscatedPrivateMembers)
    {
        try
        {
            var result = _service.ApplyBatch(
                project.FullName,
                plansDir.FullName,
                outputDir?.FullName,
                forbidNonPrivateParams,
                renameObfuscatedPrivateMembers);
            _files.Write(_serializer.Serialize(result, SerializationFormat.Json), "-");
            return result.Passed ? 0 : 1;
        }
        catch (Exception error)
        {
            _logger.LogError("Polish apply-batch failed: {Error}", error.Message);
            return 2;
        }
    }

    public int Export(DirectoryInfo? runsDir, DirectoryInfo? outputDir, DirectoryInfo? root,
        string assembly = "Assembly-CSharp")
    {
        try
        {
            var resolvedRuns = runsDir?.FullName;
            var resolvedOutput = outputDir?.FullName;
            if (resolvedRuns is null || resolvedOutput is null)
            {
                var repoRoot = _repos.GetRepoRoot(root?.FullName ?? Environment.CurrentDirectory);
                resolvedRuns ??= Path.Combine(repoRoot, "tools", "deno", "class-polish", "runs");
                resolvedOutput ??= Path.Combine(repoRoot, "extracted", "polished-cs");
            }

            var summary = _exporter.Export(resolvedRuns, resolvedOutput, assembly);
            _files.Write(_serializer.Serialize(summary, SerializationFormat.Json), "-");
            return 0;
        }
        catch (Exception error)
        {
            _logger.LogError("Polish export failed: {Error}", error.Message);
            return 2;
        }
    }
}
