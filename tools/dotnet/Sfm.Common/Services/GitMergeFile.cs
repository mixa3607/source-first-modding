using CliWrap;

namespace Sfm.Common.Services;

public readonly record struct GitMerge3WayResult(bool Clean, byte[] Content);

public static class GitMergeFile
{
    public static async Task<(bool Clean, string Content)> MergeTextAsync(
        string oursPath,
        string basePath,
        string theirsPath,
        string oursLabel,
        string baseLabel,
        string theirsLabel,
        CancellationToken cancellationToken)
    {
        var res = await WslInterop.RunExeAsync(
            "git",
            BuildMergeArgs(oursPath, basePath, theirsPath, oursLabel, baseLabel, theirsLabel),
            isWindowsExe: false,
            validation: CommandResultValidation.None,
            cancellationToken: cancellationToken);

        if (res.ExitCode is < 0 or > 127)
            throw new InvalidOperationException($"git merge-file failed (exit {res.ExitCode}): {res.StandardError.Trim()}");

        return (res.ExitCode == 0, res.StandardOutput);
    }

    public static async Task<GitMerge3WayResult> MergeBytesAsync(
        byte[] oursBytes,
        byte[] baseBytes,
        byte[] theirsBytes,
        string labelPath,
        CancellationToken cancellationToken)
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"sfm-merge-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            var oursTmp = Path.Combine(tempDir, "ours");
            var baseTmp = Path.Combine(tempDir, "base");
            var theirsTmp = Path.Combine(tempDir, "theirs");
            await File.WriteAllBytesAsync(oursTmp, oursBytes, cancellationToken);
            await File.WriteAllBytesAsync(baseTmp, baseBytes, cancellationToken);
            await File.WriteAllBytesAsync(theirsTmp, theirsBytes, cancellationToken);

            var res = await WslInterop.RunExeBinaryAsync(
                "git",
                BuildMergeArgs(oursTmp, baseTmp, theirsTmp, $"working ({labelPath})", "upstream-prev", "upstream-next"),
                isWindowsExe: false,
                validation: CommandResultValidation.None,
                cancellationToken: cancellationToken);

            if (res.ExitCode is < 0 or > 127)
                throw new InvalidOperationException($"git merge-file failed for '{labelPath}' (exit {res.ExitCode}): {res.StandardError.Trim()}");

            return new GitMerge3WayResult(res.ExitCode == 0, res.StandardOutput);
        }
        finally
        {
            FileOps.TryDeleteDirectory(tempDir);
        }
    }

    private static string[] BuildMergeArgs(
        string oursPath,
        string basePath,
        string theirsPath,
        string oursLabel,
        string baseLabel,
        string theirsLabel) =>
    [
        "merge-file", "-p",
        "-L", oursLabel,
        "-L", baseLabel,
        "-L", theirsLabel,
        oursPath,
        basePath,
        theirsPath,
    ];
}
