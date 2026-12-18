using System.Diagnostics;
using System.Text;
using Microsoft.Extensions.Logging;
using Sfm.Common.Services;

namespace Sfm.AssetRipper.Pipeline.Modifiers.Shaders;

/// <summary>
/// Disassembles a deduplicated batch of DXBC containers via Windows
/// <c>C:\Windows\System32\d3dcompiler_47.dll</c> using a single
/// <see cref="WslInterop.RunPowerShellAsync"/> call and temp binary files.
/// </summary>
internal static class WindowsD3DDisassembler
{
    private const string WorkerCSharp = """
        using System;
        using System.IO;
        using System.Runtime.InteropServices;

        public static class SfmD3DBatchDisassembler
        {
            [UnmanagedFunctionPointer(CallingConvention.StdCall)]
            private delegate IntPtr GetBufferPointerFn(IntPtr self);

            [UnmanagedFunctionPointer(CallingConvention.StdCall)]
            private delegate UIntPtr GetBufferSizeFn(IntPtr self);

            [UnmanagedFunctionPointer(CallingConvention.StdCall)]
            private delegate uint ReleaseFn(IntPtr self);

            [DllImport("d3dcompiler_47.dll", CharSet = CharSet.Ansi, ExactSpelling = true, CallingConvention = CallingConvention.StdCall)]
            private static extern int D3DDisassemble(
                IntPtr pSrcData,
                UIntPtr srcDataSize,
                uint flags,
                [MarshalAs(UnmanagedType.LPStr)] string szComments,
                out IntPtr ppDisassembly);

            public static void Run(string inputPath, string outputPath)
            {
                using (var br = new BinaryReader(File.OpenRead(inputPath)))
                using (var bw = new BinaryWriter(File.Create(outputPath)))
                {
                    int count = br.ReadInt32();
                    bw.Write(count);

                    for (int i = 0; i < count; i++)
                    {
                        int len = br.ReadInt32();
                        byte[] buf = br.ReadBytes(len);
                        IntPtr blob = IntPtr.Zero;
                        GCHandle handle = GCHandle.Alloc(buf, GCHandleType.Pinned);
                        int hr;
                        try
                        {
                            hr = D3DDisassemble(handle.AddrOfPinnedObject(), (UIntPtr)buf.Length, 0u, "// ", out blob);
                        }
                        finally
                        {
                            handle.Free();
                        }

                        if (hr != 0 || blob == IntPtr.Zero)
                        {
                            bw.Write(hr != 0 ? hr : -1);
                            bw.Write(0);
                            continue;
                        }

                        IntPtr vtbl = Marshal.ReadIntPtr(blob);
                        var getPtr = (GetBufferPointerFn)Marshal.GetDelegateForFunctionPointer(
                            Marshal.ReadIntPtr(vtbl, 3 * IntPtr.Size), typeof(GetBufferPointerFn));
                        var getSize = (GetBufferSizeFn)Marshal.GetDelegateForFunctionPointer(
                            Marshal.ReadIntPtr(vtbl, 4 * IntPtr.Size), typeof(GetBufferSizeFn));
                        var release = (ReleaseFn)Marshal.GetDelegateForFunctionPointer(
                            Marshal.ReadIntPtr(vtbl, 2 * IntPtr.Size), typeof(ReleaseFn));

                        try
                        {
                            IntPtr ptr = getPtr(blob);
                            int textLen = checked((int)(ulong)getSize(blob));
                            if (ptr == IntPtr.Zero || textLen <= 0)
                            {
                                bw.Write(hr);
                                bw.Write(0);
                            }
                            else
                            {
                                byte[] textBytes = new byte[textLen];
                                Marshal.Copy(ptr, textBytes, 0, textLen);
                                while (textLen > 0 && textBytes[textLen - 1] == 0)
                                    textLen--;
                                bw.Write(hr);
                                bw.Write(textLen);
                                bw.Write(textBytes, 0, textLen);
                            }
                        }
                        finally
                        {
                            release(blob);
                        }
                    }
                }
            }
        }
        """;

    public static Dictionary<string, string> DisassembleBatch(
        IReadOnlyDictionary<string, byte[]> uniqueBlobs,
        ILogger logger)
    {
        var results = new Dictionary<string, string>(uniqueBlobs.Count, StringComparer.Ordinal);
        if (uniqueBlobs.Count == 0)
            return results;

        var entries = uniqueBlobs.ToList();
        var sw = Stopwatch.StartNew();
        var tempDir = Path.Combine(Path.GetTempPath(), $"sfm-d3d-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);

        try
        {
            var inputPath = Path.Combine(tempDir, "in.bin");
            var outputPath = Path.Combine(tempDir, "out.bin");

            using (var bw = new BinaryWriter(File.Create(inputPath)))
            {
                bw.Write(entries.Count);
                foreach (var (_, blob) in entries)
                {
                    bw.Write(blob.Length);
                    bw.Write(blob);
                }
            }

            var winInputPath = WslInterop.EscapePowerShellSingleQuoted(WslInterop.ToWindowsPath(inputPath));
            var winOutputPath = WslInterop.EscapePowerShellSingleQuoted(WslInterop.ToWindowsPath(outputPath));

            var script = $$"""
                $cs = @'
                {{WorkerCSharp}}
                '@
                $null = Add-Type -TypeDefinition $cs -Language CSharp
                [SfmD3DBatchDisassembler]::Run('{{winInputPath}}', '{{winOutputPath}}')
                """;

            var psResult = WslInterop.RunPowerShellAsync(script, timeout: TimeSpan.FromMinutes(5))
                .GetAwaiter()
                .GetResult();
            if (!string.IsNullOrWhiteSpace(psResult.StandardError))
                logger.LogWarning("d3dcompiler_47.dll PowerShell stderr: {Stderr}", psResult.StandardError.TrimEnd());

            var failed = 0;
            using (var br = new BinaryReader(File.OpenRead(outputPath)))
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
                    var textBytes = textLen > 0 ? br.ReadBytes(textLen) : [];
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

            sw.Stop();
            logger.LogInformation(
                "Disassembled {Succeeded}/{Total} unique DXBC containers via Windows d3dcompiler_47.dll ({Failed} failed) in {DurationMs} ms",
                results.Count,
                entries.Count,
                failed,
                sw.ElapsedMilliseconds);

            return results;
        }
        finally
        {
            TryDeleteDirectory(tempDir);
        }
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
