using System.Text;
using CliWrap;
using CliWrap.Buffered;
using Microsoft.Extensions.Logging;

namespace Sfm.Common.Services;

public static class WslInterop
{
    private const string PowerShellPrelude = """
        $ErrorActionPreference = 'Stop'
        $ProgressPreference = 'SilentlyContinue'
        $__sfmUtf8 = [System.Text.UTF8Encoding]::new($false)
        [Console]::InputEncoding = $__sfmUtf8
        [Console]::OutputEncoding = $__sfmUtf8
        $OutputEncoding = $__sfmUtf8
        """;

    private static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(60);

    public static bool IsWindowsPath(string path) =>
        (path.Length >= 3 && char.IsAsciiLetter(path[0]) && path[1] == ':' && path[2] is '\\' or '/')
        || path.StartsWith(@"\\", StringComparison.Ordinal);

    public static string EscapePowerShellSingleQuoted(string value) =>
        value.Replace("'", "''", StringComparison.Ordinal);

    public static async Task<BufferedCommandResult> RunWindowsExeAsync(
        string executablePath,
        IEnumerable<string> arguments,
        string? workingDirectory = null,
        TimeSpan? timeout = null,
        CommandResultValidation validation = CommandResultValidation.ZeroExitCode,
        PipeSource? standardInput = null,
        bool stripCarriageReturns = true,
        CancellationToken cancellationToken = default)
    {
        var resolvedExe = OperatingSystem.IsLinux() && IsWindowsPath(executablePath)
            ? await ToWslPathAsync(executablePath, cancellationToken)
            : executablePath;

        var command = Cli.Wrap(resolvedExe)
            .WithArguments(arguments)
            .WithStandardInputPipe(standardInput ?? PipeSource.Null)
            .WithValidation(validation);

        var resolvedWorkingDirectory = await ResolveWorkingDirectoryAsync(workingDirectory, cancellationToken);
        if (resolvedWorkingDirectory is not null)
            command = command.WithWorkingDirectory(resolvedWorkingDirectory);

        using var cts = CreateTimeoutCts(timeout, cancellationToken);
        var result = await command.ExecuteBufferedAsync(FileOps.Utf8NoBom, FileOps.Utf8NoBom, cts.Token);
        return stripCarriageReturns ? StripCarriageReturns(result) : result;
    }

    public static Task<BufferedCommandResult> RunPowerShellAsync(
        string script,
        TimeSpan? timeout = null,
        string? workingDirectory = null,
        CommandResultValidation validation = CommandResultValidation.ZeroExitCode,
        bool stripCarriageReturns = true,
        CancellationToken cancellationToken = default)
    {
        var fullScript = PowerShellPrelude + "\n" + script;
        var encoded = Convert.ToBase64String(Encoding.Unicode.GetBytes(fullScript));
        return RunWindowsExeAsync(
            "powershell.exe",
            ["-NoProfile", "-NonInteractive", "-InputFormat", "None", "-OutputFormat", "Text", "-EncodedCommand", encoded],
            workingDirectory: workingDirectory,
            timeout: timeout,
            validation: validation,
            stripCarriageReturns: stripCarriageReturns,
            cancellationToken: cancellationToken);
    }

    public static Task<BufferedCommandResult> RunPowerShellFileAsync(
        string windowsScriptPath,
        TimeSpan? timeout = null,
        string? workingDirectory = null,
        CommandResultValidation validation = CommandResultValidation.ZeroExitCode,
        bool stripCarriageReturns = true,
        CancellationToken cancellationToken = default) =>
        RunWindowsExeAsync(
            "powershell.exe",
            ["-NoProfile", "-NonInteractive", "-InputFormat", "None", "-OutputFormat", "Text", "-ExecutionPolicy", "Bypass", "-File", windowsScriptPath],
            workingDirectory: workingDirectory,
            timeout: timeout,
            validation: validation,
            stripCarriageReturns: stripCarriageReturns,
            cancellationToken: cancellationToken);

    public static string RunPowerShell(string script, TimeSpan? timeout = null, ILogger? logger = null)
    {
        var result = RunPowerShellAsync(script, timeout).GetAwaiter().GetResult();
        if (!string.IsNullOrWhiteSpace(result.StandardError))
        {
            if (logger is not null)
                logger.LogWarning("PowerShell stderr: {Stderr}", result.StandardError.TrimEnd());
            else
                Console.Error.Write(result.StandardError);
        }

        return result.StandardOutput.Trim();
    }

    public static Task<string> ToWindowsPathAsync(string path, CancellationToken cancellationToken = default) =>
        RunWslPathAsync("-w", path, cancellationToken);

    public static Task<string> ToWslPathAsync(string path, CancellationToken cancellationToken = default) =>
        RunWslPathAsync("-u", path, cancellationToken);

    public static string ToWindowsPath(string path) => ToWindowsPathAsync(path).GetAwaiter().GetResult();

    private static async Task<string?> ResolveWorkingDirectoryAsync(
        string? workingDirectory,
        CancellationToken cancellationToken)
    {
        if (!OperatingSystem.IsLinux())
            return string.IsNullOrWhiteSpace(workingDirectory) ? null : workingDirectory;

        if (!string.IsNullOrWhiteSpace(workingDirectory))
        {
            return IsWindowsPath(workingDirectory)
                ? await ToWslPathAsync(workingDirectory, cancellationToken)
                : workingDirectory;
        }

        if (Environment.CurrentDirectory.StartsWith("/mnt/", StringComparison.Ordinal))
            return null;

        return Directory.Exists("/mnt/c") ? "/mnt/c" : null;
    }

    private static BufferedCommandResult StripCarriageReturns(BufferedCommandResult result)
    {
        if (!result.StandardOutput.Contains('\r') && !result.StandardError.Contains('\r'))
            return result;

        return new BufferedCommandResult(
            result.ExitCode,
            result.StartTime,
            result.ExitTime,
            result.StandardOutput.Replace("\r", string.Empty, StringComparison.Ordinal),
            result.StandardError.Replace("\r", string.Empty, StringComparison.Ordinal));
    }

    private static async Task<string> RunWslPathAsync(string flag, string path, CancellationToken cancellationToken)
    {
        using var cts = CreateTimeoutCts(DefaultTimeout, cancellationToken);
        var result = await Cli.Wrap("wslpath")
            .WithArguments([flag, path])
            .WithStandardInputPipe(PipeSource.Null)
            .ExecuteBufferedAsync(FileOps.Utf8NoBom, FileOps.Utf8NoBom, cts.Token);
        return result.StandardOutput.Trim();
    }

    private static CancellationTokenSource CreateTimeoutCts(TimeSpan? timeout, CancellationToken parent)
    {
        var cts = CancellationTokenSource.CreateLinkedTokenSource(parent);
        var effectiveTimeout = timeout ?? DefaultTimeout;
        if (effectiveTimeout > TimeSpan.Zero)
            cts.CancelAfter(effectiveTimeout);
        return cts;
    }
}
