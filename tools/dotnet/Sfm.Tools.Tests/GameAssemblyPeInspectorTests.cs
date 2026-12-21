using System.Buffers.Binary;
using System.Text;
using Sfm.Tools.Services.Il2Cpp;
using Xunit;

namespace Sfm.Tools.Tests;

public sealed class GameAssemblyPeInspectorTests
{
    [Fact]
    public void Inspect_ParsesFh4ChainedUnwindAndFh3Funclets()
    {
        var dir = Directory.CreateTempSubdirectory("sfm-pe-inspect-").FullName;
        try
        {
            var pePath = Path.Combine(dir, "GameAssembly.dll");
            File.WriteAllBytes(pePath, BuildSyntheticEhPe());

            var inspector = new GameAssemblyPeInspector();
            var report = inspector.Inspect(
                pePath,
                ["0x180001000", "0x180001100", "0x180001200", "0x180001300"]);

            Assert.Equal(0x180000000UL, report.ImageBase);
            Assert.Equal(0x180004000UL, report.ImageEnd);

            var fh4Funclets = report.Funclets["0x180001000"];
            Assert.Equal(2, fh4Funclets.Count);
            Assert.Equal(0x180001400UL, fh4Funclets[0].Address);
            Assert.Equal([0x180001040UL], fh4Funclets[0].Continuations);
            Assert.True(fh4Funclets[0].IsCatchAll);
            Assert.Equal(0x180001500UL, fh4Funclets[1].Address);
            Assert.Empty(fh4Funclets[1].Continuations);
            Assert.False(fh4Funclets[1].IsCatchAll);

            var chainedFunclets = report.Funclets["0x180001100"];
            Assert.Equal(2, chainedFunclets.Count);
            Assert.Equal(0x180001400UL, chainedFunclets[0].Address);
            Assert.Equal([0x180001140UL], chainedFunclets[0].Continuations);
            Assert.True(chainedFunclets[0].IsCatchAll);
            Assert.Equal(0x180001500UL, chainedFunclets[1].Address);
            Assert.False(chainedFunclets[1].IsCatchAll);

            var fh3 = Assert.Single(report.Funclets["0x180001200"]);
            Assert.Equal(0x180001500UL, fh3.Address);
            Assert.Empty(fh3.Continuations);
            Assert.False(fh3.IsCatchAll);

            Assert.Empty(report.Funclets["0x180001300"]);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    private static byte[] BuildSyntheticEhPe()
    {
        var bytes = new byte[0x600];
        var span = bytes.AsSpan();

        static void WriteAscii(Span<byte> target, int offset, string text) =>
            Encoding.ASCII.GetBytes(text, target[offset..]);

        // DOS header -> PE header at 0x80
        WriteAscii(span, 0, "MZ");
        BinaryPrimitives.WriteUInt32LittleEndian(span[0x3C..], 0x80u);

        // PE signature + COFF header (2 sections, PE32+ optional header size 0xF0)
        WriteAscii(span, 0x80, "PE\0\0");
        BinaryPrimitives.WriteUInt16LittleEndian(span[0x84..], 0x8664); // AMD64
        BinaryPrimitives.WriteUInt16LittleEndian(span[0x86..], 2); // NumberOfSections
        BinaryPrimitives.WriteUInt16LittleEndian(span[0x94..], 0xF0); // SizeOfOptionalHeader
        BinaryPrimitives.WriteUInt16LittleEndian(span[0x96..], 0x2022); // EXECUTABLE_IMAGE | LARGE_ADDRESS_AWARE | DLL

        // PE32+ Optional Header at 0x98
        const int opt = 0x98;
        BinaryPrimitives.WriteUInt16LittleEndian(span[opt..], 0x020B); // PE32+
        BinaryPrimitives.WriteUInt64LittleEndian(span[(opt + 24)..], 0x180000000UL); // ImageBase
        BinaryPrimitives.WriteUInt32LittleEndian(span[(opt + 32)..], 0x1000u); // SectionAlignment
        BinaryPrimitives.WriteUInt32LittleEndian(span[(opt + 36)..], 0x200u); // FileAlignment
        BinaryPrimitives.WriteUInt32LittleEndian(span[(opt + 56)..], 0x4000u); // SizeOfImage
        BinaryPrimitives.WriteUInt32LittleEndian(span[(opt + 60)..], 0x200u); // SizeOfHeaders
        BinaryPrimitives.WriteUInt32LittleEndian(span[(opt + 108)..], 16u); // NumberOfRvaAndSizes
        // DataDirectory[3] = EXCEPTION (.pdata at RVA 0x2000, 6 entries * 12 bytes = 72)
        BinaryPrimitives.WriteUInt32LittleEndian(span[(opt + 112 + 3 * 8)..], 0x2000u);
        BinaryPrimitives.WriteUInt32LittleEndian(span[(opt + 112 + 3 * 8 + 4)..], 6u * 12u);

        // Section headers at 0x188
        static void WriteSection(Span<byte> target, int idx, string name, uint rva, uint rawPtr)
        {
            var s = 0x188 + idx * 40;
            WriteAscii(target, s, name);
            BinaryPrimitives.WriteUInt32LittleEndian(target[(s + 8)..], 0x200u);
            BinaryPrimitives.WriteUInt32LittleEndian(target[(s + 12)..], rva);
            BinaryPrimitives.WriteUInt32LittleEndian(target[(s + 16)..], 0x200u);
            BinaryPrimitives.WriteUInt32LittleEndian(target[(s + 20)..], rawPtr);
            BinaryPrimitives.WriteUInt32LittleEndian(target[(s + 36)..], 0x40000040u); // INITIALIZED_DATA | MEM_READ
        }

        WriteSection(span, 0, ".pdata", 0x2000u, 0x200u);
        WriteSection(span, 1, ".xdata", 0x3000u, 0x400u);

        // .pdata (file offset 0x200, RVA 0x2000)
        (uint Begin, uint End, uint Unwind)[] entries =
        [
            (0x1000u, 0x1100u, 0x3000u),
            (0x1100u, 0x1180u, 0x3010u),
            (0x1200u, 0x1300u, 0x3100u),
            (0x1300u, 0x1380u, 0x3180u),
            (0x1400u, 0x1440u, 0x3180u),
            (0x1500u, 0x1540u, 0x3180u),
        ];
        for (var i = 0; i < entries.Length; i++)
        {
            var off = 0x200 + i * 12;
            BinaryPrimitives.WriteUInt32LittleEndian(span[off..], entries[i].Begin);
            BinaryPrimitives.WriteUInt32LittleEndian(span[(off + 4)..], entries[i].End);
            BinaryPrimitives.WriteUInt32LittleEndian(span[(off + 8)..], entries[i].Unwind);
        }

        // .xdata (file offset 0x400, RVA 0x3000)
        const int x = 0x400;
        bytes[x + 0x00] = (1 << 3) | 1;
        BinaryPrimitives.WriteUInt32LittleEndian(span[(x + 0x04)..], 0x1000u);
        BinaryPrimitives.WriteUInt32LittleEndian(span[(x + 0x08)..], 0x3020u);

        bytes[x + 0x10] = (4 << 3) | 1;
        BinaryPrimitives.WriteUInt32LittleEndian(span[(x + 0x14)..], 0x1000u);
        BinaryPrimitives.WriteUInt32LittleEndian(span[(x + 0x18)..], 0x1100u);
        BinaryPrimitives.WriteUInt32LittleEndian(span[(x + 0x1C)..], 0x3000u);

        bytes[x + 0x20] = 0x10;
        BinaryPrimitives.WriteUInt32LittleEndian(span[(x + 0x21)..], 0x3040u);

        static byte Fh4Small(int n) => (byte)((n << 1) & 0xFF);
        bytes[x + 0x40] = Fh4Small(1);
        bytes[x + 0x41] = Fh4Small(0);
        bytes[x + 0x42] = Fh4Small(0);
        bytes[x + 0x43] = Fh4Small(1);
        BinaryPrimitives.WriteUInt32LittleEndian(span[(x + 0x44)..], 0x3060u);

        bytes[x + 0x60] = Fh4Small(2);
        // Handler 0: catch-all (no dispType bit 0x02), 1 continuation
        bytes[x + 0x61] = 0x10;
        BinaryPrimitives.WriteUInt32LittleEndian(span[(x + 0x62)..], 0x1400u);
        bytes[x + 0x66] = Fh4Small(0x40);
        // Handler 1: typed catch (dispType bit 0x02 set, non-zero RVA), 0 continuations
        bytes[x + 0x67] = 0x02;
        BinaryPrimitives.WriteUInt32LittleEndian(span[(x + 0x68)..], 0x3190u);
        BinaryPrimitives.WriteUInt32LittleEndian(span[(x + 0x6C)..], 0x1500u);

        bytes[x + 0x100] = (1 << 3) | 1;
        BinaryPrimitives.WriteUInt32LittleEndian(span[(x + 0x104)..], 0x1000u);
        BinaryPrimitives.WriteUInt32LittleEndian(span[(x + 0x108)..], 0x3120u);

        BinaryPrimitives.WriteUInt32LittleEndian(span[(x + 0x120)..], 0x19930522u);
        BinaryPrimitives.WriteUInt32LittleEndian(span[(x + 0x120 + 12)..], 1u);
        BinaryPrimitives.WriteUInt32LittleEndian(span[(x + 0x120 + 16)..], 0x3140u);

        BinaryPrimitives.WriteInt32LittleEndian(span[(x + 0x140 + 12)..], 1);
        BinaryPrimitives.WriteUInt32LittleEndian(span[(x + 0x140 + 16)..], 0x3160u);

        BinaryPrimitives.WriteUInt32LittleEndian(span[(x + 0x160 + 4)..], 0x3190u);
        BinaryPrimitives.WriteUInt32LittleEndian(span[(x + 0x160 + 12)..], 0x1500u);

        bytes[x + 0x180] = 1;

        // Read-only float constants at RVA 0x3190 and 0x31a0
        BinaryPrimitives.WriteSingleLittleEndian(span[(x + 0x190)..], 1.5f);
        BinaryPrimitives.WriteSingleLittleEndian(span[(x + 0x1a0)..], 1.0f);
        BinaryPrimitives.WriteSingleLittleEndian(span[(x + 0x1a4)..], 2.0f);
        BinaryPrimitives.WriteSingleLittleEndian(span[(x + 0x1a8)..], 3.0f);
        BinaryPrimitives.WriteSingleLittleEndian(span[(x + 0x1ac)..], 0.0f);

        return bytes;
    }
}
