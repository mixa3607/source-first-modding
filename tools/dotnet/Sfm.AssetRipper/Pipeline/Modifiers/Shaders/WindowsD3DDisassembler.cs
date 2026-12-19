using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;
using Microsoft.Extensions.Logging;

namespace Sfm.AssetRipper.Pipeline.Modifiers.Shaders;

/// <summary>
/// Disassembles a deduplicated batch of DXBC containers via Windows
/// <c>d3dcompiler_47.dll</c> — directly in-process on Windows, or over binary stdin/stdout
/// pipes through the compiled <c>Sfm.D3DDisassembler.exe</c> helper under WSL2.
/// </summary>
internal static class WindowsD3DDisassembler
{
    private const string HelperExeName = "Sfm.D3DDisassembler.exe";

    [ComImport]
    [Guid("8BA5FB08-5195-40e2-AC58-0D989C3A0102")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface ID3DBlob
    {
        [PreserveSig]
        IntPtr GetBufferPointer();

        [PreserveSig]
        UIntPtr GetBufferSize();
    }

    [DllImport("d3dcompiler_47.dll", CharSet = CharSet.Ansi, ExactSpelling = true, CallingConvention = CallingConvention.StdCall)]
    private static extern int D3DDisassemble(
        byte[] pSrcData,
        UIntPtr srcDataSize,
        uint flags,
        [MarshalAs(UnmanagedType.LPStr)] string szComments,
        out ID3DBlob? ppDisassembly);

    public static Dictionary<string, string> DisassembleBatch(
        IReadOnlyDictionary<string, byte[]> uniqueBlobs,
        ILogger logger)
    {
        var results = new Dictionary<string, string>(uniqueBlobs.Count, StringComparer.Ordinal);
        if (uniqueBlobs.Count == 0)
            return results;

        var entries = uniqueBlobs.ToList();
        var sw = Stopwatch.StartNew();
        var failed = OperatingSystem.IsWindows()
            ? DisassembleInProcess(entries, results)
            : DisassembleViaHelper(entries, results, logger);

        sw.Stop();
        logger.LogInformation(
            "Disassembled {Succeeded}/{Total} unique DXBC containers via Windows d3dcompiler_47.dll ({Failed} failed) in {DurationMs} ms",
            results.Count,
            entries.Count,
            failed,
            sw.ElapsedMilliseconds);

        return results;
    }

    [SupportedOSPlatform("windows")]
    private static int DisassembleInProcess(
        List<KeyValuePair<string, byte[]>> entries,
        Dictionary<string, string> results)
    {
        var failed = 0;
        foreach (var (key, blob) in entries)
        {
            var hr = D3DDisassemble(blob, (UIntPtr)blob.Length, 0u, "// ", out var disasmBlob);
            if (hr != 0 || disasmBlob is null)
            {
                failed++;
                continue;
            }

            try
            {
                var ptr = disasmBlob.GetBufferPointer();
                var textLen = checked((int)disasmBlob.GetBufferSize());
                if (ptr != IntPtr.Zero && textLen > 0)
                {
                    var textBytes = new byte[textLen];
                    Marshal.Copy(ptr, textBytes, 0, textLen);
                    while (textLen > 0 && textBytes[textLen - 1] == 0)
                        textLen--;
                    var text = Encoding.UTF8.GetString(textBytes, 0, textLen).Replace("\0", string.Empty, StringComparison.Ordinal);
                    if (!string.IsNullOrEmpty(text))
                    {
                        results[key] = text;
                        continue;
                    }
                }

                failed++;
            }
            finally
            {
                Marshal.ReleaseComObject(disasmBlob);
            }
        }

        return failed;
    }

    private static int DisassembleViaHelper(
        List<KeyValuePair<string, byte[]>> entries,
        Dictionary<string, string> results,
        ILogger logger)
    {
        var helperPath = Path.Combine(AppContext.BaseDirectory, HelperExeName);
        if (!File.Exists(helperPath))
            throw new FileNotFoundException($"Missing Windows D3D disassembler helper: '{helperPath}'.", helperPath);

        EnsureExecutableOnUnix(helperPath);

        var psi = new ProcessStartInfo(helperPath)
        {
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            WorkingDirectory = Directory.Exists("/mnt/c") ? "/mnt/c" : Environment.CurrentDirectory,
        };

        using var process = Process.Start(psi)
                            ?? throw new InvalidOperationException($"Failed to start '{helperPath}'.");

        var stderrTask = process.StandardError.ReadToEndAsync();
        var stdinStream = process.StandardInput.BaseStream;
        var writeTask = Task.Run(() =>
        {
            using var bw = new BinaryWriter(stdinStream, Encoding.UTF8, leaveOpen: false);
            bw.Write(entries.Count);
            foreach (var (_, blob) in entries)
            {
                bw.Write(blob.Length);
                bw.Write(blob);
            }

            bw.Flush();
        });

        var failed = 0;
        using (var br = new BinaryReader(process.StandardOutput.BaseStream, Encoding.UTF8, leaveOpen: true))
        {
            var count = br.ReadInt32();
            if (count != entries.Count)
            {
                throw new InvalidDataException(
                    $"d3dcompiler_47.dll batch count mismatch: expected {entries.Count}, got {count}.");
            }

            for (var i = 0; i < count; i++)
            {
                var hr = br.ReadInt32();
                var textLen = br.ReadInt32();
                var textBytes = textLen > 0 ? ReadExact(process.StandardOutput.BaseStream, textLen) : [];
                if (hr == 0 && textBytes.Length > 0)
                {
                    var text = Encoding.UTF8.GetString(textBytes).Replace("\0", string.Empty, StringComparison.Ordinal);
                    if (!string.IsNullOrEmpty(text))
                    {
                        results[entries[i].Key] = text;
                        continue;
                    }
                }

                failed++;
            }
        }

        writeTask.GetAwaiter().GetResult();
        if (!process.WaitForExit((int)TimeSpan.FromMinutes(5).TotalMilliseconds))
        {
            process.Kill(entireProcessTree: true);
            throw new TimeoutException($"{HelperExeName} timed out after 5 minutes.");
        }

        var stderr = stderrTask.GetAwaiter().GetResult();
        if (!string.IsNullOrWhiteSpace(stderr))
            logger.LogWarning("{Helper} stderr: {Stderr}", HelperExeName, stderr.TrimEnd());

        if (process.ExitCode != 0)
            throw new InvalidOperationException($"{HelperExeName} exited with code {process.ExitCode}: {stderr.TrimEnd()}");

        return failed;
    }

    private static void EnsureExecutableOnUnix(string path)
    {
        if (!OperatingSystem.IsLinux() && !OperatingSystem.IsMacOS())
            return;

        var mode = File.GetUnixFileMode(path);
        if ((mode & UnixFileMode.UserExecute) == 0)
            File.SetUnixFileMode(path, mode | UnixFileMode.UserExecute | UnixFileMode.GroupExecute | UnixFileMode.OtherExecute);
    }

    private static byte[] ReadExact(Stream stream, int length)
    {
        var buffer = new byte[length];
        var offset = 0;
        while (offset < length)
        {
            var read = stream.Read(buffer, offset, length - offset);
            if (read <= 0)
                throw new EndOfStreamException($"Expected {length} bytes from {HelperExeName}, got {offset}.");
            offset += read;
        }

        return buffer;
    }
}
