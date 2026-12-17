using System.Globalization;
using Sfm.Tools.Services;

namespace Sfm.Tools.Commands.GameProfiles.Profile;

internal sealed class GameProcess
{
    public static (string ProcessName, string ExecutableName) NormalizeExeName(string exeName)
    {
        var trimmed = exeName.Trim();
        if (trimmed.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
        {
            trimmed = trimmed[..^4];
        }

        if (string.IsNullOrWhiteSpace(trimmed)
            || trimmed.Contains('/')
            || trimmed.Contains('\\')
            || trimmed.Contains("..", StringComparison.Ordinal))
        {
            throw new InvalidDataException($"Invalid game.exeName '{exeName}': expected a single executable name without path separators.");
        }

        return (trimmed, $"{trimmed}.exe");
    }

    public int? GetPidOfGame(string workDir, string exeName)
    {
        var (processName, executableName) = NormalizeExeName(exeName);
        var exePath = Path.Combine(workDir, executableName);
        if (!File.Exists(exePath))
        {
            return null;
        }

        var executable = WslInterop.EscapePowerShellSingleQuoted(WslInterop.ToWindowsPath(exePath));
        var psProcessName = WslInterop.EscapePowerShellSingleQuoted(processName);
        var script = $$"""
                       $exe = '{{executable}}'
                       Get-Process -Name '{{psProcessName}}' -ErrorAction SilentlyContinue |
                           Where-Object { $_.Path -eq $exe } |
                           ForEach-Object { $_.Id }
                       exit 0
                       """;
        var output = WslInterop.RunPowerShell(script);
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
        var (processName, executableName) = NormalizeExeName(exeName);
        var exePath = Path.Combine(workDir, executableName);
        if (!File.Exists(exePath))
        {
            return null;
        }

        var executable = WslInterop.EscapePowerShellSingleQuoted(WslInterop.ToWindowsPath(exePath));
        var psProcessName = WslInterop.EscapePowerShellSingleQuoted(processName);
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
        var output = WslInterop.RunPowerShell(script);
        return string.IsNullOrEmpty(output) ? null : int.Parse(output, CultureInfo.InvariantCulture);
    }

    public int RunGameFromDir(string workDir, string exeName)
    {
        var (_, executableName) = NormalizeExeName(exeName);
        var psExecutableName = WslInterop.EscapePowerShellSingleQuoted(executableName);
        var script = $"""
                      $env:SEE_MASK_NOZONECHECKS = '1'
                      $directory = '{WslInterop.EscapePowerShellSingleQuoted(WslInterop.ToWindowsPath(workDir))}'
                      $exe = Join-Path $directory '{psExecutableName}'
                      $game = Start-Process -FilePath $exe -WorkingDirectory $directory -PassThru
                      $game.Id
                      """;
        return int.Parse(WslInterop.RunPowerShell(script), CultureInfo.InvariantCulture);
    }
}
