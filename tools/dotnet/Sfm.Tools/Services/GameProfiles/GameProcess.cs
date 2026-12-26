using System.Globalization;
using System.Text;
using Microsoft.Extensions.Logging;
using Sfm.Common.Services;

namespace Sfm.Tools.Services.GameProfiles;

internal sealed class GameProcess
{
    private readonly ILogger<GameProcess> _logger;

    public GameProcess(ILogger<GameProcess> logger)
    {
        _logger = logger;
    }

    public int? GetPidOfGame(string workDir, string exeName)
    {
        if (!TryPrepareExeQuery(workDir, exeName, out var processName, out var exePath, out var executable, out var psProcessName))
        {
            return null;
        }

        var script = $$"""
                       $exe = '{{executable}}'
                       Get-Process -Name '{{psProcessName}}' -ErrorAction SilentlyContinue |
                           Where-Object { $_.Path -eq $exe } |
                           ForEach-Object { $_.Id }
                       exit 0
                       """;
        var output = WslInterop.RunPowerShell(script, logger: _logger);
        if (string.IsNullOrEmpty(output))
        {
            return null;
        }

        var pids = output
            .Split(['\r', '\n',], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(line => int.Parse(line, CultureInfo.InvariantCulture))
            .ToArray();

        return pids.Length switch
        {
            0 => null,
            1 => pids[0],
            _ => throw new InvalidOperationException(
                $"Multiple {processName} processes ({string.Join(", ", pids)}) are running from '{exePath}'."),
        };
    }

    public int? StopGameFromDir(string workDir, string exeName)
    {
        if (!TryPrepareExeQuery(workDir, exeName, out _, out _, out var executable, out var psProcessName))
        {
            return null;
        }

        var script = $$"""
                       $exe = '{{executable}}'
                       $processes = @(Get-Process -Name '{{psProcessName}}' -ErrorAction SilentlyContinue |
                           Where-Object { $_.Path -eq $exe })
                       if ($processes.Count -gt 1) {
                           $ids = ($processes | ForEach-Object { $_.Id }) -join ', '
                           throw "Multiple {{psProcessName}} processes ($ids) are running from '$exe'."
                       }
                       if ($processes.Count -eq 0) {
                           exit 0
                       }
                       $process = $processes[0]
                       Stop-Process -Id $process.Id -Force
                       $process.WaitForExit()
                       $process.Id
                       exit 0
                       """;
        var output = WslInterop.RunPowerShell(script, logger: _logger);
        return string.IsNullOrEmpty(output) ? null : int.Parse(output, CultureInfo.InvariantCulture);
    }

    private static (string ProcessName, string ExecutableName) SplitExeName(string exeName)
    {
        var processName = exeName.Trim();
        if (processName.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
        {
            processName = processName[..^4];
        }

        return (processName, $"{processName}.exe");
    }

    private static bool TryPrepareExeQuery(
        string workDir,
        string exeName,
        out string processName,
        out string exePath,
        out string psExecutablePath,
        out string psProcessName)
    {
        var (normalizedProcessName, executableName) = SplitExeName(exeName);
        processName = normalizedProcessName;
        exePath = Path.Combine(workDir, executableName);
        if (!File.Exists(exePath))
        {
            psExecutablePath = string.Empty;
            psProcessName = string.Empty;
            return false;
        }

        psExecutablePath = WslInterop.EscapePowerShellSingleQuoted(WslInterop.ToWindowsPath(exePath));
        psProcessName = WslInterop.EscapePowerShellSingleQuoted(processName);
        return true;
    }

    public int RunGameFromDir(string workDir, string exeName, IReadOnlyList<string>? exeArgs = null)
    {
        var (_, executableName) = SplitExeName(exeName);
        var psExecutableName = WslInterop.EscapePowerShellSingleQuoted(executableName);
        var argSetup = string.Empty;
        var argClause = string.Empty;
        if (exeArgs is { Count: > 0 })
        {
            var joinedArgs = WslInterop.JoinWindowsArguments(exeArgs);
            var argsBase64 = Convert.ToBase64String(Encoding.UTF8.GetBytes(joinedArgs));
            argSetup = $"\n$gameArgs = [System.Text.Encoding]::UTF8.GetString([System.Convert]::FromBase64String('{argsBase64}'))";
            argClause = " -ArgumentList $gameArgs";
        }

        var script = $"""
                      $env:SEE_MASK_NOZONECHECKS = '1'
                      $directory = '{WslInterop.EscapePowerShellSingleQuoted(WslInterop.ToWindowsPath(workDir))}'
                      $exe = Join-Path $directory '{psExecutableName}'{argSetup}
                      $game = Start-Process -FilePath $exe -WorkingDirectory $directory{argClause} -PassThru
                      $game.Id
                      """;
        return int.Parse(WslInterop.RunPowerShell(script, logger: _logger), CultureInfo.InvariantCulture);
    }
}
