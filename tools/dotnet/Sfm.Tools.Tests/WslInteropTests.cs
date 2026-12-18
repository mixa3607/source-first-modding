using CliWrap;
using Sfm.Common.Services;
using Xunit;

namespace Sfm.Tools.Tests;

[Trait("Category", "WslInterop")]
public sealed class WslInteropTests
{
    [Fact]
    public async Task RunWindowsExeResolvesWindowsPathsAndStripsCrByDefault()
    {
        var ct = TestContext.Current.CancellationToken;
        var winPowershell = @"C:\Windows\System32\WindowsPowerShell\v1.0\powershell.exe";
        var script = "[Console]::Write(\"a`r`nb`r`n\"); (Get-Location).Path";

        var stripped = await WslInterop.RunWindowsExeAsync(
            winPowershell,
            ["-NoProfile", "-NonInteractive", "-InputFormat", "None", "-OutputFormat", "Text", "-Command", script],
            workingDirectory: @"C:\Windows",
            cancellationToken: ct);

        Assert.DoesNotContain('\r', stripped.StandardOutput);
        Assert.Equal("a\nb\nC:\\Windows", stripped.StandardOutput.TrimEnd('\n'));

        var raw = await WslInterop.RunWindowsExeAsync(
            winPowershell,
            ["-NoProfile", "-NonInteractive", "-InputFormat", "None", "-OutputFormat", "Text", "-Command", script],
            workingDirectory: @"C:\Windows",
            stripCarriageReturns: false,
            cancellationToken: ct);

        Assert.Contains("\r\n", raw.StandardOutput, StringComparison.Ordinal);
    }

    [Fact]
    public async Task RunPowerShellHandlesUtf8AndSuppressesProgressClixml()
    {
        var ct = TestContext.Current.CancellationToken;
        var result = await WslInterop.RunPowerShellAsync(
            """
            Write-Progress -Activity 'test' -Status 'running' -PercentComplete 50
            [Console]::WriteLine('Привет, мир')
            [Console]::Error.WriteLine('warn-line')
            """,
            validation: CommandResultValidation.None,
            cancellationToken: ct);

        Assert.Equal(0, result.ExitCode);
        Assert.DoesNotContain('\r', result.StandardOutput);
        Assert.DoesNotContain('\r', result.StandardError);
        Assert.DoesNotContain("#< CLIXML", result.StandardError, StringComparison.Ordinal);
        Assert.Contains("Привет, мир", result.StandardOutput, StringComparison.Ordinal);
        Assert.Contains("warn-line", result.StandardError, StringComparison.Ordinal);
    }
}
