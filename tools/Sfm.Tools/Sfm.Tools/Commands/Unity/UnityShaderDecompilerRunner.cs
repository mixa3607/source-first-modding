using System.Text;
using CliWrap;
using CliWrap.Buffered;

namespace Sfm.Tools.Commands.Unity;

internal static class UnityShaderDecompilerRunner
{
    public static Task<(int Ok, int Failed)> DecompileBatchAsync(
        string decompilerExe,
        List<string> dxbcFiles,
        CancellationToken cancellationToken) =>
        OperatingSystem.IsWindows()
            ? DecompileWindowsAsync(decompilerExe, dxbcFiles, cancellationToken)
            : DecompileViaWslAsync(decompilerExe, dxbcFiles, cancellationToken);

    public static string ReplaceDxbcSuffix(string dxbcPath, string newSuffix) =>
        dxbcPath.EndsWith(".dxbc", StringComparison.OrdinalIgnoreCase)
            ? dxbcPath[..^".dxbc".Length] + newSuffix
            : dxbcPath + newSuffix;

    private static async Task<(int Ok, int Failed)> DecompileWindowsAsync(
        string decompilerExe,
        List<string> dxbcFiles,
        CancellationToken cancellationToken)
    {
        var stagingDir = Path.Combine(Path.GetTempPath(), $"sfm-dxbc-{Guid.NewGuid():N}");
        Directory.CreateDirectory(stagingDir);
        try
        {
            var ok = 0;
            var fail = 0;
            for (var i = 0; i < dxbcFiles.Count; i++)
            {
                var src = dxbcFiles[i];
                var tmpIn = Path.Combine(stagingDir, $"s_{i:D4}.bin");
                File.Copy(src, tmpIn, overwrite: true);

                await Cli.Wrap(decompilerExe)
                    .WithArguments(["-D", tmpIn])
                    .WithValidation(CommandResultValidation.None)
                    .ExecuteBufferedAsync(cancellationToken);

                var tmpHlsl = Path.ChangeExtension(tmpIn, ".hlsl");
                if (File.Exists(tmpHlsl) && new FileInfo(tmpHlsl).Length > 0)
                {
                    var text = await File.ReadAllTextAsync(tmpHlsl, Encoding.UTF8, cancellationToken);
                    await File.WriteAllTextAsync(ReplaceDxbcSuffix(src, ".3dmigoto.hlsl"), text,
                        UnityYamlFileTools.Utf8NoBom, cancellationToken);
                    ok++;
                }
                else
                {
                    fail++;
                }
            }

            return (ok, fail);
        }
        finally
        {
            TryDeleteDirectory(stagingDir);
        }
    }

    private static async Task<(int Ok, int Failed)> DecompileViaWslAsync(
        string decompilerExe,
        List<string> dxbcFiles,
        CancellationToken cancellationToken)
    {
        var winTempResult = await Cli.Wrap("powershell.exe")
            .WithArguments(["-NoProfile", "-NonInteractive", "-InputFormat", "None", "-Command", "[System.IO.Path]::GetTempPath()"])
            .ExecuteBufferedAsync(cancellationToken);
        var wslTempRoot = await WslPathAsync("-u", winTempResult.StandardOutput.Trim(), cancellationToken);

        var stagingDir = Path.Combine(wslTempRoot, $"sfm-dxbc-{Guid.NewGuid():N}");
        var binDir = Path.Combine(stagingDir, "_bin");
        Directory.CreateDirectory(binDir);

        try
        {
            var exeParent = Path.GetDirectoryName(decompilerExe)
                            ?? throw new InvalidOperationException($"Invalid decompiler path: '{decompilerExe}'.");
            foreach (var file in Directory.EnumerateFiles(exeParent))
                File.Copy(file, Path.Combine(binDir, Path.GetFileName(file)), overwrite: true);

            var winExe = await WslPathAsync("-w", Path.Combine(binDir, Path.GetFileName(decompilerExe)),
                cancellationToken);
            var winStaging = await WslPathAsync("-w", stagingDir, cancellationToken);

            var psLines = new List<string> { $"$exe = '{EscapePsSingleQuoted(winExe)}'" };
            var mapping = new List<(string OrigPath, string TmpBin)>(dxbcFiles.Count);

            for (var i = 0; i < dxbcFiles.Count; i++)
            {
                var fileName = $"s_{i:D4}.bin";
                var tmpBin = Path.Combine(stagingDir, fileName);
                File.Copy(dxbcFiles[i], tmpBin, overwrite: true);
                psLines.Add($"& $exe -D '{EscapePsSingleQuoted($"{winStaging}\\{fileName}")}' *> $null");
                mapping.Add((dxbcFiles[i], tmpBin));
            }

            var psFile = Path.Combine(stagingDir, "run.ps1");
            await File.WriteAllTextAsync(psFile, string.Join("\r\n", psLines) + "\r\n", UnityYamlFileTools.Utf8NoBom,
                cancellationToken);
            var winPs = await WslPathAsync("-w", psFile, cancellationToken);

            await Cli.Wrap("powershell.exe")
                .WithArguments(["-NoProfile", "-NonInteractive", "-InputFormat", "None", "-ExecutionPolicy", "Bypass", "-File", winPs])
                .ExecuteBufferedAsync(cancellationToken);

            var ok = 0;
            var fail = 0;
            foreach (var (origPath, tmpBin) in mapping)
            {
                var tmpHlsl = Path.ChangeExtension(tmpBin, ".hlsl");
                if (File.Exists(tmpHlsl) && new FileInfo(tmpHlsl).Length > 0)
                {
                    var text = await File.ReadAllTextAsync(tmpHlsl, Encoding.UTF8, cancellationToken);
                    await File.WriteAllTextAsync(ReplaceDxbcSuffix(origPath, ".3dmigoto.hlsl"), text,
                        UnityYamlFileTools.Utf8NoBom, cancellationToken);
                    ok++;
                }
                else
                {
                    fail++;
                }
            }

            return (ok, fail);
        }
        finally
        {
            TryDeleteDirectory(stagingDir);
        }
    }

    private static string EscapePsSingleQuoted(string value) =>
        value.Replace("'", "''", StringComparison.Ordinal);

    private static async Task<string> WslPathAsync(string flag, string path, CancellationToken cancellationToken)
    {
        var result = await Cli.Wrap("wslpath")
            .WithArguments([flag, path])
            .ExecuteBufferedAsync(cancellationToken);
        return result.StandardOutput.Trim();
    }

    private static void TryDeleteDirectory(string path)
    {
        try
        {
            if (Directory.Exists(path))
                Directory.Delete(path, recursive: true);
        }
        catch
        {
            // Best-effort temp cleanup.
        }
    }
}
