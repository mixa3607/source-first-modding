using System;
using System.IO;
using System.Runtime.InteropServices;

namespace Sfm.D3DDisassembler;

[ComImport]
[Guid("8BA5FB08-5195-40e2-AC58-0D989C3A0102")]
[InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface ID3DBlob
{
    [PreserveSig]
    IntPtr GetBufferPointer();

    [PreserveSig]
    UIntPtr GetBufferSize();
}

internal static class Program
{
    [DllImport("d3dcompiler_47.dll", CharSet = CharSet.Ansi, ExactSpelling = true, CallingConvention = CallingConvention.StdCall)]
    private static extern int D3DDisassemble(
        byte[] pSrcData,
        UIntPtr srcDataSize,
        uint flags,
        [MarshalAs(UnmanagedType.LPStr)] string szComments,
        out ID3DBlob? ppDisassembly);

    public static int Main()
    {
        using var stdin = Console.OpenStandardInput();
        using var stdout = Console.OpenStandardOutput();
        using var br = new BinaryReader(stdin);
        using var bw = new BinaryWriter(stdout);

        var count = br.ReadInt32();
        bw.Write(count);

        for (var i = 0; i < count; i++)
        {
            var len = br.ReadInt32();
            var buf = ReadExact(stdin, len);
            var hr = D3DDisassemble(buf, (UIntPtr)buf.Length, 0u, "// ", out var blob);
            if (hr != 0 || blob is null)
            {
                bw.Write(hr != 0 ? hr : -1);
                bw.Write(0);
                continue;
            }

            try
            {
                var ptr = blob.GetBufferPointer();
                var textLen = checked((int)(ulong)blob.GetBufferSize());
                if (ptr == IntPtr.Zero || textLen <= 0)
                {
                    bw.Write(hr);
                    bw.Write(0);
                }
                else
                {
                    var textBytes = new byte[textLen];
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
                Marshal.ReleaseComObject(blob);
            }
        }

        bw.Flush();
        return 0;
    }

    private static byte[] ReadExact(Stream stream, int length)
    {
        var buffer = new byte[length];
        var offset = 0;
        while (offset < length)
        {
            var read = stream.Read(buffer, offset, length - offset);
            if (read <= 0)
                throw new EndOfStreamException($"Expected {length} bytes from stdin, got {offset}.");
            offset += read;
        }

        return buffer;
    }
}
