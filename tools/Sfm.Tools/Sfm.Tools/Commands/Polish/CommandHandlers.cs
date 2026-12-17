using Microsoft.Extensions.Logging;
using Sfm.Tools.Services;
using Sfm.Tools.Services.Serialization;
using Sfm.Tools.Utils.CommandLine;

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

    public int Scan(FileInfo project, DirectoryInfo? overridesDir, int top, bool renameObfuscatedPrivateMembers) =>
        CommandExecution.RunJson(
            _logger,
            _files,
            _serializer,
            "Polish scan",
            () => _service.Scan(project.FullName, overridesDir?.FullName, top, renameObfuscatedPrivateMembers));

    public int Inspect(FileInfo project, FileInfo target, int maxIncoming, bool renameObfuscatedPrivateMembers) =>
        CommandExecution.RunJson(
            _logger,
            _files,
            _serializer,
            "Polish inspect",
            () => _service.Inspect(project.FullName, target.FullName, maxIncoming, renameObfuscatedPrivateMembers));

    public int Apply(
        FileInfo project,
        FileInfo target,
        FileInfo plan,
        FileInfo? output,
        bool renameObfuscatedPrivateMembers) =>
        CommandExecution.RunJson(
            _logger,
            _files,
            _serializer,
            "Polish apply",
            () => _service.Apply(
                project.FullName,
                target.FullName,
                plan.FullName,
                output?.FullName,
                renameObfuscatedPrivateMembers),
            result => result.Passed ? 0 : 1);

    public int ApplyBatch(
        FileInfo project,
        DirectoryInfo plansDir,
        DirectoryInfo? outputDir,
        bool renameObfuscatedPrivateMembers) =>
        CommandExecution.RunJson(
            _logger,
            _files,
            _serializer,
            "Polish apply-batch",
            () => _service.ApplyBatch(
                project.FullName,
                plansDir.FullName,
                outputDir?.FullName,
                renameObfuscatedPrivateMembers),
            result => result.Passed ? 0 : 1);

    public int Export(DirectoryInfo? runsDir, DirectoryInfo? outputDir, DirectoryInfo? root,
        string assembly = "Assembly-CSharp") =>
        CommandExecution.RunJson(
            _logger,
            _files,
            _serializer,
            "Polish export",
            () =>
            {
                var resolvedRuns = runsDir?.FullName;
                var resolvedOutput = outputDir?.FullName;
                if (resolvedRuns is null || resolvedOutput is null)
                {
                    var repoRoot = _repos.GetRepoRoot(root?.FullName);
                    resolvedRuns ??= Path.Combine(repoRoot, "tools", "deno", "class-polish", "runs");
                    resolvedOutput ??= Path.Combine(repoRoot, "extracted", "polished-cs");
                }

                return _exporter.Export(resolvedRuns, resolvedOutput, assembly);
            });
}
