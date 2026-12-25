using System.Text;
using CliWrap;
using CliWrap.Buffered;
using Microsoft.Extensions.Logging;

namespace Sfm.Tools.Services.Unity.Bootstrap;

internal sealed class UnityBootstrapProcessRunner(ILogger<UnityBootstrapProcessRunner> logger)
{
    private readonly ILogger<UnityBootstrapProcessRunner> _logger = logger;

    public async Task SyncDirectoryAsync(
        string src,
        string dest,
        bool dryRun,
        IReadOnlyList<string> excludes,
        bool deleteExtraneous,
        CancellationToken cancellationToken)
    {
        _logger.LogInformation("Syncing {Src} -> {Dest} (delete={Delete})", src, dest, deleteExtraneous);
        if (dryRun) return;
        Directory.CreateDirectory(dest);

        var args = new List<string>(excludes.Count + 5) { "-rc", "--exclude=.git" };
        if (deleteExtraneous)
            args.Add("--delete");
        foreach (var pattern in excludes)
            args.Add($"--exclude={pattern}");
        args.Add($"{src.TrimEnd('/', '\\')}/");
        args.Add($"{dest.TrimEnd('/', '\\')}/");

        var result = await Cli.Wrap("rsync")
            .WithArguments(args)
            .WithValidation(CommandResultValidation.None)
            .ExecuteBufferedAsync(Encoding.UTF8, Encoding.UTF8, cancellationToken);

        if (result.ExitCode != 0)
        {
            var output = !string.IsNullOrWhiteSpace(result.StandardError)
                ? result.StandardError.Trim()
                : result.StandardOutput.Trim();
            throw new InvalidOperationException($"rsync failed (exit {result.ExitCode}): {output}");
        }
    }

    public async Task<int> RunUnityCompileAsync(
        string targetDir,
        bool dryRun,
        string? unityExe,
        CancellationToken cancellationToken)
    {
        if (dryRun) return 0;
        var logPath = Path.Combine(targetDir, "Logs", "batch-compile.log");
        if (File.Exists(logPath))
            File.Delete(logPath);

        var unitySh = Path.Combine(targetDir, "Tools", "unity.sh");
        var cmd = Cli.Wrap("bash")
            .WithArguments([unitySh, "compile"])
            .WithWorkingDirectory(targetDir)
            .WithValidation(CommandResultValidation.None);

        if (!string.IsNullOrEmpty(unityExe))
            cmd = cmd.WithEnvironmentVariables(env => env.Set("UNITY_EXE", unityExe));

        var result = await cmd.ExecuteBufferedAsync(Encoding.UTF8, Encoding.UTF8, cancellationToken);
        if (result.ExitCode != 0)
        {
            var detail = !string.IsNullOrWhiteSpace(result.StandardError)
                ? result.StandardError.Trim()
                : result.StandardOutput.Trim();
            if (!File.Exists(logPath))
                throw new InvalidOperationException($"Tools/unity.sh compile did not produce a compile log (exit {result.ExitCode}): {detail}");
            if (!string.IsNullOrEmpty(detail))
                _logger.LogWarning("Tools/unity.sh compile exited {ExitCode}: {Output}", result.ExitCode, detail);
        }

        return result.ExitCode;
    }

    public static void AssertNoUpmResolutionErrors(string targetDir, bool dryRun)
    {
        if (dryRun) return;
        var logPath = Path.Combine(targetDir, "Logs", "batch-compile.log");
        if (!File.Exists(logPath)) return;

        var logText = File.ReadAllText(logPath);
        var errIdx = logText.IndexOf("An error occurred while resolving packages:", StringComparison.Ordinal);
        if (errIdx < 0) return;

        var snippetLen = Math.Min(600, logText.Length - errIdx);
        var lines = logText.Substring(errIdx, snippetLen)
            .Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries)
            .Take(8);
        throw new InvalidOperationException($"Unity Package Manager failed to resolve packages:\n{string.Join('\n', lines)}");
    }
}
