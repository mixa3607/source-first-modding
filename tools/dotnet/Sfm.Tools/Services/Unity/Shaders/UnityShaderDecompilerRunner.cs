using System.Text;
using CliWrap;
using CliWrap.Buffered;
using Sfm.Common.Services;

namespace Sfm.Tools.Services.Unity.Shaders;

public interface IUnityShaderDecompilerRunner
{
    Task<(int Ok, int Failed)> DecompileBatchAsync(
        string decompilerExe,
        IReadOnlyList<string> dxbcFiles,
        CancellationToken cancellationToken);
}

internal sealed class UnityShaderDecompilerRunner : IUnityShaderDecompilerRunner
{
    public Task<(int Ok, int Failed)> DecompileBatchAsync(
        string decompilerExe,
        IReadOnlyList<string> dxbcFiles,
        CancellationToken cancellationToken) =>
        OperatingSystem.IsWindows()
            ? DecompileWindowsAsync(decompilerExe, dxbcFiles, cancellationToken)
            : DecompileViaWslAsync(decompilerExe, dxbcFiles, cancellationToken);

    private static async Task<(int Ok, int Failed)> DecompileWindowsAsync(
        string decompilerExe,
        IReadOnlyList<string> dxbcFiles,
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

                if (await TryCollectDecompiledHlslAsync(src, tmpIn, cancellationToken))
                    ok++;
                else
                    fail++;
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
        IReadOnlyList<string> dxbcFiles,
        CancellationToken cancellationToken)
    {
        var winTempResult = await WslInterop.RunPowerShellAsync(
            "[System.IO.Path]::GetTempPath()",
            cancellationToken: cancellationToken);
        var wslTempRoot = await WslInterop.ToWslPathAsync(winTempResult.StandardOutput.Trim(), cancellationToken);

        var stagingDir = Path.Combine(wslTempRoot, $"sfm-dxbc-{Guid.NewGuid():N}");
        var binDir = Path.Combine(stagingDir, "_bin");
        Directory.CreateDirectory(binDir);

        try
        {
            var exeParent = Path.GetDirectoryName(decompilerExe)
                            ?? throw new InvalidOperationException($"Invalid decompiler path: '{decompilerExe}'.");
            foreach (var file in Directory.EnumerateFiles(exeParent))
                File.Copy(file, Path.Combine(binDir, Path.GetFileName(file)), overwrite: true);

            var winExe = await WslInterop.ToWindowsPathAsync(Path.Combine(binDir, Path.GetFileName(decompilerExe)),
                cancellationToken);
            var winStaging = await WslInterop.ToWindowsPathAsync(stagingDir, cancellationToken);

            var psLines = new List<string> { $"$exe = '{WslInterop.EscapePowerShellSingleQuoted(winExe)}'" };
            var mapping = new List<(string OrigPath, string TmpBin)>(dxbcFiles.Count);

            for (var i = 0; i < dxbcFiles.Count; i++)
            {
                var fileName = $"s_{i:D4}.bin";
                var tmpBin = Path.Combine(stagingDir, fileName);
                File.Copy(dxbcFiles[i], tmpBin, overwrite: true);
                psLines.Add($"& $exe -D '{WslInterop.EscapePowerShellSingleQuoted($"{winStaging}\\{fileName}")}' *> $null");
                mapping.Add((dxbcFiles[i], tmpBin));
            }

            var psFile = Path.Combine(stagingDir, "run.ps1");
            await File.WriteAllTextAsync(psFile, string.Join("\r\n", psLines) + "\r\n", FileOps.Utf8Bom,
                cancellationToken);
            var winPs = await WslInterop.ToWindowsPathAsync(psFile, cancellationToken);

            await WslInterop.RunPowerShellFileAsync(
                winPs,
                timeout: TimeSpan.FromMinutes(10),
                validation: CommandResultValidation.None,
                cancellationToken: cancellationToken);

            var ok = 0;
            var fail = 0;
            foreach (var (origPath, tmpBin) in mapping)
            {
                if (await TryCollectDecompiledHlslAsync(origPath, tmpBin, cancellationToken))
                    ok++;
                else
                    fail++;
            }

            return (ok, fail);
        }
        finally
        {
            TryDeleteDirectory(stagingDir);
        }
    }

    private static async Task<bool> TryCollectDecompiledHlslAsync(
        string origDxbcPath,
        string tmpBinPath,
        CancellationToken cancellationToken)
    {
        var tmpHlsl = Path.ChangeExtension(tmpBinPath, ".hlsl");
        if (!File.Exists(tmpHlsl) || new FileInfo(tmpHlsl).Length == 0)
            return false;

        var text = await File.ReadAllTextAsync(tmpHlsl, Encoding.UTF8, cancellationToken);
        var outputPath = UnityShaderFileNames.ReplaceDxbcSuffix(origDxbcPath, UnityShaderFileNames.DecompiledHlslSuffix);
        await File.WriteAllTextAsync(outputPath, text, FileOps.Utf8NoBom, cancellationToken);
        return true;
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
