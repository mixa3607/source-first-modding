using CliWrap;
using CliWrap.Buffered;

namespace Sfm.Common.Services;

public sealed class GitRepoClient
{
    private static readonly TimeSpan DefaultGitTimeout = TimeSpan.FromMinutes(15);

    private readonly string _gitExe;
    private readonly string _repoArgPath;
    private readonly string? _workingDir;
    private readonly bool _isWindowsGit;

    private GitRepoClient(string gitExe, string repoArgPath, string? workingDir, bool isWindowsGit)
    {
        _gitExe = gitExe;
        _repoArgPath = repoArgPath;
        _workingDir = workingDir;
        _isWindowsGit = isWindowsGit;
    }

    public static async Task<GitRepoClient> CreateAsync(string targetDir, CancellationToken cancellationToken)
    {
        var fullTarget = Path.GetFullPath(targetDir);
        var resolvedTarget = Directory.Exists(fullTarget)
            ? new DirectoryInfo(fullTarget).ResolveLinkTarget(returnFinalTarget: true)?.FullName ?? fullTarget
            : fullTarget;

        if (OperatingSystem.IsLinux() && resolvedTarget.StartsWith("/mnt/", StringComparison.Ordinal))
        {
            var winPath = await WslInterop.ToWindowsPathAsync(resolvedTarget, cancellationToken);
            return new GitRepoClient("git.exe", winPath, workingDir: null, isWindowsGit: true);
        }

        return new GitRepoClient("git", fullTarget, workingDir: fullTarget, isWindowsGit: false);
    }

    public async Task<BufferedCommandResult> ExecuteAsync(
        IReadOnlyList<string> args,
        string? standardInput = null,
        CommandResultValidation validation = CommandResultValidation.ZeroExitCode,
        CancellationToken cancellationToken = default)
    {
        var fullArgs = BuildFullArgs(args);
        var pipeIn = standardInput is not null
            ? PipeSource.FromString(standardInput, FileOps.Utf8NoBom)
            : PipeSource.Null;

        var res = await WslInterop.RunExeAsync(
            _gitExe,
            fullArgs,
            isWindowsExe: _isWindowsGit,
            workingDirectory: _workingDir,
            timeout: DefaultGitTimeout,
            validation: CommandResultValidation.None,
            stripCarriageReturns: _isWindowsGit,
            standardInput: pipeIn,
            cancellationToken: cancellationToken);

        if (validation == CommandResultValidation.ZeroExitCode && res.ExitCode != 0)
        {
            var detail = !string.IsNullOrWhiteSpace(res.StandardError)
                ? res.StandardError.Trim()
                : res.StandardOutput.Trim();
            throw new InvalidOperationException($"git {string.Join(' ', args)} failed (exit {res.ExitCode}): {detail}");
        }

        return res;
    }

    public async Task<string> RunAsync(
        IReadOnlyList<string> args,
        string? standardInput = null,
        CancellationToken cancellationToken = default) =>
        (await ExecuteAsync(args, standardInput, CommandResultValidation.ZeroExitCode, cancellationToken)).StandardOutput;

    public async Task<byte[]> RunBinaryAsync(
        IReadOnlyList<string> args,
        CancellationToken cancellationToken = default)
    {
        var res = await WslInterop.RunExeBinaryAsync(
            _gitExe,
            BuildFullArgs(args),
            isWindowsExe: _isWindowsGit,
            workingDirectory: _workingDir,
            timeout: DefaultGitTimeout,
            validation: CommandResultValidation.None,
            cancellationToken: cancellationToken);

        if (res.ExitCode != 0)
            throw new InvalidOperationException($"git {string.Join(' ', args)} failed (exit {res.ExitCode}): {res.StandardError.Trim()}");

        return res.StandardOutput;
    }

    public async Task<string?> TryRevParseAsync(IReadOnlyList<string> revParseArgs, CancellationToken cancellationToken)
    {
        var res = await ExecuteAsync(["rev-parse", .. revParseArgs], validation: CommandResultValidation.None, cancellationToken: cancellationToken);
        if (res.ExitCode != 0)
            return null;
        var val = res.StandardOutput.Trim();
        return string.IsNullOrEmpty(val) ? null : val;
    }

    public Task<string?> TryRevParseCommitAsync(string gitRef, CancellationToken cancellationToken) =>
        TryRevParseAsync(["--verify", "--quiet", $"{gitRef}^{{commit}}"], cancellationToken);

    public async Task<string> RevParseCommitAsync(string gitRef, CancellationToken cancellationToken) =>
        await TryRevParseCommitAsync(gitRef, cancellationToken)
        ?? throw new InvalidOperationException($"Git ref '{gitRef}' does not resolve to a commit.");

    public async Task<string> ResolveGitPathAsync(string targetDir, string relativeGitPath, CancellationToken cancellationToken)
    {
        var raw = (await RunAsync(["rev-parse", "--git-path", relativeGitPath], cancellationToken: cancellationToken)).Trim();
        if (_isWindowsGit && WslInterop.IsWindowsPath(raw))
            return await WslInterop.ToWslPathAsync(raw, cancellationToken);
        return Path.IsPathRooted(raw) ? raw : Path.GetFullPath(raw, targetDir);
    }

    public async Task<string?> TryGetCurrentBranchAsync(CancellationToken cancellationToken)
    {
        var res = await ExecuteAsync(["symbolic-ref", "--quiet", "--short", "HEAD"], validation: CommandResultValidation.None, cancellationToken: cancellationToken);
        return res.ExitCode == 0 ? res.StandardOutput.Trim() : null;
    }

    public async Task<string?> TryGetConfigAsync(string key, CancellationToken cancellationToken)
    {
        var res = await ExecuteAsync(["config", "--get", key], validation: CommandResultValidation.None, cancellationToken: cancellationToken);
        return res.ExitCode == 0 ? res.StandardOutput.Trim() : null;
    }

    public async Task<string?> MergeBaseAsync(string commitA, string commitB, CancellationToken cancellationToken)
    {
        var res = await ExecuteAsync(["merge-base", commitA, commitB], validation: CommandResultValidation.None, cancellationToken: cancellationToken);
        return res.ExitCode == 0 ? res.StandardOutput.Trim() : null;
    }

    private List<string> BuildFullArgs(IReadOnlyList<string> args)
    {
        var full = new List<string>(args.Count + 6)
        {
            "-C", _repoArgPath,
            "-c", "core.quotepath=false",
            "-c", "core.longpaths=true",
        };
        full.AddRange(args);
        return full;
    }
}
