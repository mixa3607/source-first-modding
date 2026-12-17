using System.Text;
using CliWrap;
using CliWrap.Buffered;

namespace Sfm.Tools.Services;

internal static class WslInterop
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

    public static string EscapePowerShellSingleQuoted(string value) =>
        value.Replace("'", "''", StringComparison.Ordinal);

    public static Task<BufferedCommandResult> RunPowerShellAsync(
        string script,
        TimeSpan? timeout = null,
        CommandResultValidation validation = CommandResultValidation.ZeroExitCode,
        CancellationToken cancellationToken = default)
    {
        var fullScript = PowerShellPrelude + "\n" + script;
        var encoded = Convert.ToBase64String(Encoding.Unicode.GetBytes(fullScript));
        return ExecutePowerShellAsync(
            ["-NoProfile", "-NonInteractive", "-InputFormat", "None", "-EncodedCommand", encoded],
            timeout,
            validation,
            cancellationToken);
    }

    public static Task<BufferedCommandResult> RunPowerShellFileAsync(
        string windowsScriptPath,
        TimeSpan? timeout = null,
        CommandResultValidation validation = CommandResultValidation.ZeroExitCode,
        CancellationToken cancellationToken = default) =>
        ExecutePowerShellAsync(
            ["-NoProfile", "-NonInteractive", "-InputFormat", "None", "-ExecutionPolicy", "Bypass", "-File", windowsScriptPath],
            timeout,
            validation,
            cancellationToken);

    public static string RunPowerShell(string script, TimeSpan? timeout = null)
    {
        var result = RunPowerShellAsync(script, timeout).GetAwaiter().GetResult();
        if (!string.IsNullOrEmpty(result.StandardError))
            Console.Error.Write(result.StandardError);
        return result.StandardOutput.Trim();
    }

    public static Task<string> ToWindowsPathAsync(string path, CancellationToken cancellationToken = default) =>
        RunWslPathAsync("-w", path, cancellationToken);

    public static Task<string> ToWslPathAsync(string path, CancellationToken cancellationToken = default) =>
        RunWslPathAsync("-u", path, cancellationToken);

    public static string ToWindowsPath(string path) => ToWindowsPathAsync(path).GetAwaiter().GetResult();

    private static async Task<BufferedCommandResult> ExecutePowerShellAsync(
        string[] arguments,
        TimeSpan? timeout,
        CommandResultValidation validation,
        CancellationToken cancellationToken)
    {
        var command = Cli.Wrap("powershell.exe")
            .WithArguments(arguments)
            .WithValidation(validation);

        if (OperatingSystem.IsLinux() && Directory.Exists("/mnt/c"))
            command = command.WithWorkingDirectory("/mnt/c");

        using var cts = CreateTimeoutCts(timeout ?? DefaultTimeout, cancellationToken);
        return await command.ExecuteBufferedAsync(Encoding.UTF8, Encoding.UTF8, cts.Token);
    }

    private static async Task<string> RunWslPathAsync(string flag, string path, CancellationToken cancellationToken)
    {
        using var cts = CreateTimeoutCts(DefaultTimeout, cancellationToken);
        var result = await Cli.Wrap("wslpath")
            .WithArguments([flag, path])
            .ExecuteBufferedAsync(Encoding.UTF8, Encoding.UTF8, cts.Token);
        return result.StandardOutput.Trim();
    }

    private static CancellationTokenSource CreateTimeoutCts(TimeSpan timeout, CancellationToken parent)
    {
        var cts = CancellationTokenSource.CreateLinkedTokenSource(parent);
        cts.CancelAfter(timeout);
        return cts;
    }
}
