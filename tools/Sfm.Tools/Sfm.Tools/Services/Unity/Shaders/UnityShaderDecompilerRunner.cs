using System.Text;
using CliWrap;
using CliWrap.Buffered;

namespace Sfm.Tools.Services.Unity.Shaders;

public interface IUnityShaderDecompilerRunner
{
    Task<(int Ok, int Failed)> DecompileBatchAsync(
        string decompilerExe,
        IReadOnlyList<string> dxbcFiles,
        CancellationToken cancellationToken);

    string ReplaceDxbcSuffix(string dxbcPath, string newSuffix);
}

internal sealed class UnityShaderDecompilerRunner : IUnityShaderDecompilerRunner
{
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    public Task<(int Ok, int Failed)> DecompileBatchAsync(
        string decompilerExe,
        IReadOnlyList<string> dxbcFiles,
        CancellationToken cancellationToken) =>
        OperatingSystem.IsWindows()
            ? DecompileWindowsAsync(decompilerExe, dxbcFiles, cancellationToken)
            : DecompileViaWslAsync(decompilerExe, dxbcFiles, cancellationToken);

    public string ReplaceDxbcSuffix(string dxbcPath, string newSuffix) =>
        ReplaceDxbcSuffixCore(dxbcPath, newSuffix);

    private static string ReplaceDxbcSuffixCore(string dxbcPath, string newSuffix) =>
        dxbcPath.EndsWith(".dxbc", StringComparison.OrdinalIgnoreCase)
            ? dxbcPath[..^".dxbc".Length] + newSuffix
            : dxbcPath + newSuffix;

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

                var tmpHlsl = Path.ChangeExtension(tmpIn, ".hlsl");
                if (File.Exists(tmpHlsl) && new FileInfo(tmpHlsl).Length > 0)
                {
                    var text = await File.ReadAllTextAsync(tmpHlsl, Encoding.UTF8, cancellationToken);
                    await File.WriteAllTextAsync(ReplaceDxbcSuffixCore(src, ".3dmigoto.hlsl"), text,
                        Utf8NoBom, cancellationToken);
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
            await File.WriteAllTextAsync(psFile, string.Join("\r\n", psLines) + "\r\n", WslInterop.Utf8Bom,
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
                var tmpHlsl = Path.ChangeExtension(tmpBin, ".hlsl");
                if (File.Exists(tmpHlsl) && new FileInfo(tmpHlsl).Length > 0)
                {
                    var text = await File.ReadAllTextAsync(tmpHlsl, Encoding.UTF8, cancellationToken);
                    await File.WriteAllTextAsync(ReplaceDxbcSuffixCore(origPath, ".3dmigoto.hlsl"), text,
                        Utf8NoBom, cancellationToken);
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
