using System.Text;
using CliWrap;
using CliWrap.Buffered;
using CliWrap.Builders;
using Microsoft.Extensions.Logging;

namespace Sfm.Common.Services;

public sealed class BinaryCommandResult(
    int exitCode,
    DateTimeOffset startTime,
    DateTimeOffset exitTime,
    byte[] standardOutput,
    string standardError)
    : CommandResult(exitCode, startTime, exitTime)
{
    public byte[] StandardOutput { get; } = standardOutput;

    public string StandardError { get; } = standardError;
}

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
        value
            .Replace("'", "''", StringComparison.Ordinal)
            .Replace("\u2018", "\u2018\u2018", StringComparison.Ordinal)
            .Replace("\u2019", "\u2019\u2019", StringComparison.Ordinal)
            .Replace("\u201A", "\u201A\u201A", StringComparison.Ordinal)
            .Replace("\u201B", "\u201B\u201B", StringComparison.Ordinal);

    /// <summary>
    /// Validates a single Windows command-line argument against null and embedded NUL/newline characters.
    /// </summary>
    public static void ValidateWindowsArgument(string? argument, string? paramName = null)
    {
        ArgumentNullException.ThrowIfNull(argument, paramName);
        if (argument.IndexOfAny(['\0', '\r', '\n']) >= 0)
            throw new ArgumentException("Windows command-line argument cannot contain NUL or newline characters.", paramName);
    }

    /// <summary>
    /// Validates a sequence of Windows command-line arguments.
    /// </summary>
    public static void ValidateWindowsArguments(IEnumerable<string> arguments, string? paramName = null)
    {
        ArgumentNullException.ThrowIfNull(arguments, paramName);
        foreach (var argument in arguments)
            ValidateWindowsArgument(argument, paramName);
    }

    /// <summary>
    /// Formats a single argument for Windows <c>CommandLineToArgvW</c> parsing.
    /// </summary>
    public static string QuoteWindowsArgument(string argument)
    {
        ValidateWindowsArgument(argument, nameof(argument));
        return ArgumentsBuilder.Escape(argument);
    }

    /// <summary>
    /// Joins arguments into a single Windows <c>CommandLineToArgvW</c>-compatible command line.
    /// </summary>
    public static string JoinWindowsArguments(IEnumerable<string> arguments) =>
        string.Join(' ', arguments.Select(QuoteWindowsArgument));

    public static Task<BufferedCommandResult> RunWindowsExeAsync(
        string executablePath,
        IEnumerable<string> arguments,
        string? workingDirectory = null,
        TimeSpan? timeout = null,
        CommandResultValidation validation = CommandResultValidation.ZeroExitCode,
        bool stripCarriageReturns = true,
        PipeSource? standardInput = null,
        CancellationToken cancellationToken = default) =>
        RunExeAsync(
            executablePath,
            arguments,
            isWindowsExe: true,
            workingDirectory: workingDirectory,
            timeout: timeout,
            validation: validation,
            stripCarriageReturns: stripCarriageReturns,
            standardInput: standardInput,
            cancellationToken: cancellationToken);

    public static async Task<BufferedCommandResult> RunExeAsync(
        string executablePath,
        IEnumerable<string> arguments,
        bool isWindowsExe,
        string? workingDirectory = null,
        TimeSpan? timeout = null,
        CommandResultValidation validation = CommandResultValidation.ZeroExitCode,
        bool stripCarriageReturns = false,
        PipeSource? standardInput = null,
        CancellationToken cancellationToken = default)
    {
        var resolvedExe = isWindowsExe && OperatingSystem.IsLinux() && IsWindowsPath(executablePath)
            ? await ToWslPathAsync(executablePath, cancellationToken)
            : executablePath;

        var command = Cli.Wrap(resolvedExe)
            .WithArguments(arguments)
            .WithStandardInputPipe(standardInput ?? PipeSource.Null)
            .WithValidation(validation);

        var resolvedWorkingDirectory = isWindowsExe
            ? await ResolveWorkingDirectoryAsync(workingDirectory, cancellationToken)
            : workingDirectory;
        if (!string.IsNullOrEmpty(resolvedWorkingDirectory))
            command = command.WithWorkingDirectory(resolvedWorkingDirectory);

        using var cts = CreateTimeoutCts(timeout, cancellationToken);
        var result = await command.ExecuteBufferedAsync(FileOps.Utf8NoBom, FileOps.Utf8NoBom, cts.Token);
        return stripCarriageReturns ? StripCarriageReturns(result) : result;
    }

    public static async Task<BinaryCommandResult> RunExeBinaryAsync(
        string executablePath,
        IEnumerable<string> arguments,
        bool isWindowsExe,
        string? workingDirectory = null,
        PipeSource? standardInput = null,
        TimeSpan? timeout = null,
        CommandResultValidation validation = CommandResultValidation.ZeroExitCode,
        CancellationToken cancellationToken = default)
    {
        var resolvedExe = isWindowsExe && OperatingSystem.IsLinux() && IsWindowsPath(executablePath)
            ? await ToWslPathAsync(executablePath, cancellationToken)
            : executablePath;

        using var outMs = new MemoryStream();
        using var errMs = new MemoryStream();
        var command = Cli.Wrap(resolvedExe)
            .WithArguments(arguments)
            .WithStandardInputPipe(standardInput ?? PipeSource.Null)
            .WithStandardOutputPipe(PipeTarget.ToStream(outMs))
            .WithStandardErrorPipe(PipeTarget.ToStream(errMs))
            .WithValidation(validation);

        var resolvedWorkingDirectory = isWindowsExe
            ? await ResolveWorkingDirectoryAsync(workingDirectory, cancellationToken)
            : workingDirectory;
        if (!string.IsNullOrEmpty(resolvedWorkingDirectory))
            command = command.WithWorkingDirectory(resolvedWorkingDirectory);

        using var cts = CreateTimeoutCts(timeout, cancellationToken);
        var res = await command.ExecuteAsync(cts.Token);
        var err = FileOps.Utf8NoBom.GetString(errMs.ToArray());
        if (isWindowsExe && err.Contains('\r'))
            err = err.Replace("\r", string.Empty, StringComparison.Ordinal);
        return new BinaryCommandResult(res.ExitCode, res.StartTime, res.ExitTime, outMs.ToArray(), err);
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

    public static Task<string> ResolveHostPathAsync(string path, CancellationToken cancellationToken = default) =>
        OperatingSystem.IsLinux() && IsWindowsPath(path)
            ? ToWslPathAsync(path, cancellationToken)
            : Task.FromResult(path);

    public static Task<string> ToWindowsPathIfLinuxAsync(string path, CancellationToken cancellationToken = default) =>
        OperatingSystem.IsLinux() && !IsWindowsPath(path)
            ? ToWindowsPathAsync(Path.GetFullPath(path), cancellationToken)
            : Task.FromResult(path);

    /// <summary>
    /// Translates a host file path to a Windows path on WSL, caching parent-directory translations
    /// to avoid spawning <c>wslpath</c> repeatedly for sibling files.
    /// </summary>
    public static async Task<string> ToWindowsPathCachedAsync(
        string path,
        IDictionary<string, string> dirCache,
        CancellationToken cancellationToken = default)
    {
        if (!OperatingSystem.IsLinux() || IsWindowsPath(path))
            return path;

        var fullPath = Path.GetFullPath(path);
        var dir = Path.GetDirectoryName(fullPath);
        var name = Path.GetFileName(fullPath);
        if (string.IsNullOrEmpty(dir) || string.IsNullOrEmpty(name))
            return await ToWindowsPathAsync(fullPath, cancellationToken);

        if (!dirCache.TryGetValue(dir, out var winDir))
        {
            winDir = await ToWindowsPathAsync(dir, cancellationToken);
            dirCache[dir] = winDir;
        }

        return winDir.EndsWith('\\') ? winDir + name : winDir + "\\" + name;
    }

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
