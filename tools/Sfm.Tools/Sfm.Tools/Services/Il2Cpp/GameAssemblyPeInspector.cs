using System.Buffers.Binary;
using System.Collections.Immutable;
using System.Globalization;
using System.Reflection.PortableExecutable;
using JetBrains.Annotations;

namespace Sfm.Tools.Services.Il2Cpp;

[UsedImplicitly(ImplicitUseTargetFlags.WithMembers)]
public sealed record CatchFuncletInfo(ulong Address, List<ulong> Continuations);

[UsedImplicitly(ImplicitUseTargetFlags.WithMembers)]
public sealed record PeInspectReport(
    ulong ImageBase,
    ulong ImageEnd,
    Dictionary<string, List<CatchFuncletInfo>> Funclets,
    Dictionary<string, string?> Constants);

public interface IGameAssemblyPeInspector
{
    PeInspectReport Inspect(
        string gameAssemblyPath,
        IReadOnlyList<string> funcletAddresses,
        IReadOnlyList<string> constantSpecs);
}

public sealed class GameAssemblyPeInspector : IGameAssemblyPeInspector
{
    private const byte UnwFlagEHandler = 0x01;
    private const byte UnwFlagUHandler = 0x02;
    private const byte UnwFlagChainInfo = 0x04;
    private static readonly int[] Fh4CompressedLength = [1, 2, 1, 3, 1, 2, 1, 4, 1, 2, 1, 3, 1, 2, 1, 5];
    private static readonly int[] Fh4CompressedShift = [25, 18, 25, 11, 25, 18, 25, 4, 25, 18, 25, 11, 25, 18, 25, 0];

    public PeInspectReport Inspect(
        string gameAssemblyPath,
        IReadOnlyList<string> funcletAddresses,
        IReadOnlyList<string> constantSpecs)
    {
        var fullPath = Path.GetFullPath(gameAssemblyPath);
        if (!File.Exists(fullPath))
            throw new FileNotFoundException($"GameAssembly PE file not found: '{fullPath}'.", fullPath);

        using var stream = File.OpenRead(fullPath);
        using var pe = new PEReader(stream, PEStreamOptions.LeaveOpen);
        var peHeader = pe.PEHeaders.PEHeader
                       ?? throw new InvalidDataException($"File is missing a PE optional header: '{fullPath}'.");

        var imageBase = peHeader.ImageBase;
        var imageEnd = imageBase + (ulong)peHeader.SizeOfImage;
        var sections = pe.PEHeaders.SectionHeaders;

        var funclets = new Dictionary<string, List<CatchFuncletInfo>>(StringComparer.Ordinal);
        if (funcletAddresses.Count > 0)
        {
            var pdata = ReadExceptionTable(stream, peHeader, sections);
            foreach (var rawAddress in funcletAddresses)
            {
                var va = ParseHexAddress(rawAddress, imageBase, imageEnd);
                var key = FormatHex(va);
                if (!funclets.ContainsKey(key))
                    funclets[key] = FindCatchFunclets(stream, sections, pdata, imageBase, imageEnd, va);
            }
        }

        var constants = new Dictionary<string, string?>(StringComparer.Ordinal);
        foreach (var spec in constantSpecs)
        {
            var (rawAddress, kind) = ParseConstantSpec(spec);
            var va = ParseHexAddress(rawAddress, imageBase, imageEnd);
            var normalizedKind = string.IsNullOrWhiteSpace(kind) ? null : kind.ToLowerInvariant();
            var key = normalizedKind is null ? FormatHex(va) : $"{FormatHex(va)}:{normalizedKind}";
            if (!constants.ContainsKey(key))
                constants[key] = DescribeConstant(stream, sections, imageBase, imageEnd, va, normalizedKind);
        }

        return new PeInspectReport(imageBase, imageEnd, funclets, constants);
    }

    public static string DescribeTypedValue(ReadOnlySpan<byte> value, string? kind = null)
    {
        var normalizedKind = kind?.ToLowerInvariant();
        if (normalizedKind == "byte") return $"uint8({value[0]})";
        if (normalizedKind == "word") return $"uint16({BinaryPrimitives.ReadUInt16LittleEndian(value)})";

        if (normalizedKind == "flt")
        {
            var f = BinaryPrimitives.ReadSingleLittleEndian(value);
            if (float.IsFinite(f)) return $"float({FormatFloatLiteral(f)})";
            return $"uint32({FormatHex(BinaryPrimitives.ReadUInt32LittleEndian(value))})";
        }

        if (normalizedKind == "dword")
        {
            var u32 = BinaryPrimitives.ReadUInt32LittleEndian(value);
            var i32 = BinaryPrimitives.ReadInt32LittleEndian(value);
            if (i32 is >= 0 and < 0x10000) return $"int({i32})";
            var floatText = FormatLikelyFloat32(BinaryPrimitives.ReadSingleLittleEndian(value));
            if (floatText is not null) return $"float({floatText})";
            return $"uint32({FormatHex(u32)})";
        }

        if (normalizedKind == "dbl")
        {
            var d = BinaryPrimitives.ReadDoubleLittleEndian(value);
            if (double.IsFinite(d)) return $"double({FormatDouble12(d)})";
            return $"uint64(0x{BinaryPrimitives.ReadUInt64LittleEndian(value):x})";
        }

        if (normalizedKind == "qword")
        {
            var d = BinaryPrimitives.ReadDoubleLittleEndian(value);
            if (IsLikelyDouble(d)) return $"double({FormatDouble12(d)})";
            var u64 = BinaryPrimitives.ReadUInt64LittleEndian(value);
            return u64 <= 0xffff ? $"uint64({u64})" : $"uint64(0x{u64:x})";
        }

        if (value.Length >= 16)
        {
            var a = FormatLikelyFloat32(BinaryPrimitives.ReadSingleLittleEndian(value));
            var b = FormatLikelyFloat32(BinaryPrimitives.ReadSingleLittleEndian(value[4..]));
            var c = FormatLikelyFloat32(BinaryPrimitives.ReadSingleLittleEndian(value[8..]));
            var d = FormatLikelyFloat32(BinaryPrimitives.ReadSingleLittleEndian(value[12..]));
            if (a is not null && b is not null && c is not null && d is not null)
            {
                if (a == b && a == c && a == d) return $"float({a})";
                var nonZero = (a != "0.0f" ? 1 : 0) + (b != "0.0f" ? 1 : 0) + (c != "0.0f" ? 1 : 0) + (d != "0.0f" ? 1 : 0);
                if (nonZero == 1 && a != "0.0f") return $"float({a})";
                if (nonZero <= 3 && d == "0.0f") return $"float3({a}, {b}, {c})";
                return $"float4({a}, {b}, {c}, {d})";
            }
        }

        if (value.Length >= 8)
        {
            var dbl = BinaryPrimitives.ReadDoubleLittleEndian(value);
            if (IsLikelyDouble(dbl)) return $"double({FormatDouble12(dbl)})";
        }

        if (value.Length >= 4)
        {
            var i32 = BinaryPrimitives.ReadInt32LittleEndian(value);
            if (i32 is >= 0 and < 0x10000) return $"int({i32})";
            if (value.Length < 16)
            {
                var floatText = FormatLikelyFloat32(BinaryPrimitives.ReadSingleLittleEndian(value));
                if (floatText is not null) return $"float({floatText})";
            }

            return $"uint32({FormatHex(BinaryPrimitives.ReadUInt32LittleEndian(value))})";
        }

        if (value.Length >= 2) return $"uint16({BinaryPrimitives.ReadUInt16LittleEndian(value)})";
        return $"uint8({value[0]})";
    }

    private static (string Address, string? Kind) ParseConstantSpec(string spec)
    {
        var colon = spec.IndexOf(':');
        if (colon < 0) return (spec.Trim(), null);
        return (spec[..colon].Trim(), spec[(colon + 1)..].Trim());
    }

    private static ulong ParseHexAddress(string input, ulong imageBase, ulong imageEnd)
    {
        var trimmed = input.Trim();
        var hex = trimmed.StartsWith("0x", StringComparison.OrdinalIgnoreCase) ? trimmed[2..] : trimmed;
        if (string.IsNullOrEmpty(hex) || !ulong.TryParse(hex, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var value))
            throw new InvalidDataException($"Invalid hex address: '{input}'.");

        var address = value < imageBase ? imageBase + value : value;
        if (address < imageBase || address >= imageEnd)
            throw new InvalidDataException($"Address outside GameAssembly.dll: '{input}'.");
        return address;
    }

    private static string FormatHex(ulong address) => $"0x{address:x}";

    private static int ConstantWidth(string? kind) =>
        kind switch
        {
            "byte" => 1,
            "word" => 2,
            "dword" or "flt" => 4,
            "qword" or "dbl" => 8,
            _ => 16,
        };

    private static string? DescribeConstant(
        FileStream stream,
        ImmutableArray<SectionHeader> sections,
        ulong imageBase,
        ulong imageEnd,
        ulong address,
        string? normalizedKind)
    {
        if (address < imageBase || address >= imageEnd) return null;
        var rva = address - imageBase;
        var requested = ConstantWidth(normalizedKind);
        var exactWidth = normalizedKind is "byte" or "word" or "dword" or "flt" or "qword" or "dbl";
        Span<byte> buffer = stackalloc byte[16];

        foreach (var section in sections)
        {
            if ((section.SectionCharacteristics & SectionCharacteristics.MemWrite) != 0)
                continue;

            var sectionStart = (ulong)section.VirtualAddress;
            if (rva < sectionStart) continue;
            var offset = rva - sectionStart;
            if (offset >= (ulong)section.VirtualSize || offset >= (ulong)section.SizeOfRawData)
                continue;

            var available = (int)Math.Min((ulong)section.VirtualSize - offset, (ulong)section.SizeOfRawData - offset);
            if (exactWidth && available < requested) return null;

            var toRead = Math.Min(requested, available);
            var slice = buffer[..toRead];
            stream.Position = section.PointerToRawData + (long)offset;
            var bytesRead = stream.ReadAtLeast(slice, toRead, throwOnEndOfStream: false);
            if (exactWidth && bytesRead < requested) return null;
            if (bytesRead == 0) return null;

            return DescribeTypedValue(slice[..bytesRead], normalizedKind);
        }

        return null;
    }

    private static byte[] ReadExceptionTable(
        FileStream stream,
        PEHeader peHeader,
        ImmutableArray<SectionHeader> sections)
    {
        var dir = peHeader.ExceptionTableDirectory;
        if (dir.RelativeVirtualAddress <= 0 || dir.Size < 12)
            return [];

        return ReadRvaBytes(stream, sections, (uint)dir.RelativeVirtualAddress, dir.Size) ?? [];
    }

    private static byte[]? ReadRvaBytes(
        FileStream stream,
        ImmutableArray<SectionHeader> sections,
        uint rva,
        int maxBytes)
    {
        if (maxBytes <= 0) return null;
        foreach (var section in sections)
        {
            var sectionStart = (uint)section.VirtualAddress;
            if (rva < sectionStart) continue;
            var offset = rva - sectionStart;
            if (offset >= (uint)section.VirtualSize || offset >= (uint)section.SizeOfRawData)
                continue;

            var available = Math.Min(section.VirtualSize - offset, section.SizeOfRawData - offset);
            var toRead = (int)Math.Min(maxBytes, available);
            if (toRead <= 0) return null;

            var buffer = new byte[toRead];
            stream.Position = section.PointerToRawData + offset;
            var bytesRead = stream.ReadAtLeast(buffer, toRead, throwOnEndOfStream: false);
            return bytesRead == toRead ? buffer : buffer[..bytesRead];
        }

        return null;
    }

    private readonly record struct RuntimeFunction(uint Begin, uint End, uint Unwind);

    private static RuntimeFunction? FindRuntimeFunction(ReadOnlySpan<byte> pdata, uint rva)
    {
        var count = pdata.Length / 12;
        if (count == 0) return null;
        var lo = 0;
        var hi = count - 1;
        while (lo <= hi)
        {
            var mid = (lo + hi) >>> 1;
            var off = mid * 12;
            var begin = BinaryPrimitives.ReadUInt32LittleEndian(pdata[off..]);
            var fnEnd = BinaryPrimitives.ReadUInt32LittleEndian(pdata[(off + 4)..]);
            if (rva < begin)
            {
                hi = mid - 1;
            }
            else if (rva >= fnEnd)
            {
                lo = mid + 1;
            }
            else
            {
                var unwind = BinaryPrimitives.ReadUInt32LittleEndian(pdata[(off + 8)..]);
                return new RuntimeFunction(begin, fnEnd, unwind);
            }
        }

        return null;
    }

    private static List<CatchFuncletInfo> FindCatchFunclets(
        FileStream stream,
        ImmutableArray<SectionHeader> sections,
        byte[] pdata,
        ulong imageBase,
        ulong imageEnd,
        ulong address)
    {
        if (pdata.Length < 12 || address <= imageBase || address >= imageEnd) return [];
        var rva = (uint)(address - imageBase);
        var rfNullable = FindRuntimeFunction(pdata, rva);
        if (rfNullable is null) return [];
        var rf = rfNullable.Value;

        var unwindBytes = ReadRvaBytes(stream, sections, rf.Unwind, 528);
        if (unwindBytes is null || unwindBytes.Length < 4) return [];

        for (var chain = 0; chain < 8; chain++)
        {
            var chainFlags = (byte)(unwindBytes[0] >>> 3);
            if ((chainFlags & UnwFlagChainInfo) == 0) break;
            var codes = unwindBytes[2];
            var parentOff = 4 + ((codes + 1) & ~1) * 2;
            if (parentOff + 12 > unwindBytes.Length) return [];
            var parentUnwindRva = BinaryPrimitives.ReadUInt32LittleEndian(unwindBytes.AsSpan(parentOff + 8));
            unwindBytes = ReadRvaBytes(stream, sections, parentUnwindRva, 528);
            if (unwindBytes is null || unwindBytes.Length < 4) return [];
        }

        var flags = (byte)(unwindBytes[0] >>> 3);
        if ((flags & (UnwFlagEHandler | UnwFlagUHandler)) == 0) return [];

        var codeCount = unwindBytes[2];
        var handlerDataOff = 4 + ((codeCount + 1) & ~1) * 2 + 4;
        if (handlerDataOff + 4 > unwindBytes.Length) return [];
        var funcInfoRva = BinaryPrimitives.ReadUInt32LittleEndian(unwindBytes.AsSpan(handlerDataOff));
        if (funcInfoRva == 0) return [];

        var fiBytes = ReadRvaBytes(stream, sections, funcInfoRva, 64);
        if (fiBytes is null || fiBytes.Length < 4) return [];

        var funclets = new Dictionary<ulong, SortedSet<ulong>>();
        void AddFuncletRva(uint funcletRva, IReadOnlyList<ulong>? contVas = null)
        {
            if (funcletRva == 0 || funcletRva == rf.Begin) return;
            var va = imageBase + funcletRva;
            if (va <= imageBase || va >= imageEnd) return;
            var targetRf = FindRuntimeFunction(pdata, funcletRva);
            if (targetRf is null || targetRf.Value.Begin != funcletRva) return;

            if (!funclets.TryGetValue(va, out var conts))
            {
                conts = [];
                funclets[va] = conts;
            }

            if (contVas is not null)
            {
                var fnStart = imageBase + rf.Begin;
                var fnEnd = imageBase + rf.End;
                foreach (var c in contVas)
                {
                    if (c >= fnStart && c < fnEnd)
                        conts.Add(c);
                }
            }
        }

        try
        {
            var magic = BinaryPrimitives.ReadUInt32LittleEndian(fiBytes);
            if ((magic & 0xFFFF_FFF0u) == 0x1993_0520u)
            {
                if (fiBytes.Length < 20) return [];
                var nTryBlocks = BinaryPrimitives.ReadUInt32LittleEndian(fiBytes.AsSpan(12));
                var dispTryBlockMap = BinaryPrimitives.ReadUInt32LittleEndian(fiBytes.AsSpan(16));
                if (nTryBlocks == 0 || nTryBlocks > 256 || dispTryBlockMap == 0) return [];
                var tbBytes = ReadRvaBytes(stream, sections, dispTryBlockMap, (int)(nTryBlocks * 20));
                if (tbBytes is null || tbBytes.Length < nTryBlocks * 20) return [];

                for (var i = 0; i < nTryBlocks; i++)
                {
                    var tbOff = i * 20;
                    var nCatches = BinaryPrimitives.ReadInt32LittleEndian(tbBytes.AsSpan(tbOff + 12));
                    var dispHandlers = BinaryPrimitives.ReadUInt32LittleEndian(tbBytes.AsSpan(tbOff + 16));
                    if (nCatches <= 0 || nCatches > 64 || dispHandlers == 0) continue;
                    var hBytes = ReadRvaBytes(stream, sections, dispHandlers, nCatches * 20);
                    if (hBytes is null || hBytes.Length < nCatches * 20) continue;
                    for (var j = 0; j < nCatches; j++)
                    {
                        var dispOfHandler = BinaryPrimitives.ReadUInt32LittleEndian(hBytes.AsSpan(j * 20 + 12));
                        AddFuncletRva(dispOfHandler);
                    }
                }
            }
            else
            {
                var header = fiBytes[0];
                if ((header & 0b110) != 0 || (header & 0x10) == 0) return [];
                var pos = 1;
                if ((header & 0x08) != 0) pos += 4;
                if (pos + 4 > fiBytes.Length) return [];
                var dispTryBlockMap = BinaryPrimitives.ReadUInt32LittleEndian(fiBytes.AsSpan(pos));
                if (dispTryBlockMap == 0) return [];

                var tbBytes = ReadRvaBytes(stream, sections, dispTryBlockMap, 8192);
                if (tbBytes is null) return [];
                var tbPos = 0;
                var tryCount = ReadFh4Compressed(tbBytes, ref tbPos);
                if (tryCount == 0 || tryCount > 256) return [];

                for (var i = 0; i < tryCount; i++)
                {
                    _ = ReadFh4Compressed(tbBytes, ref tbPos);
                    _ = ReadFh4Compressed(tbBytes, ref tbPos);
                    _ = ReadFh4Compressed(tbBytes, ref tbPos);
                    if (tbPos + 4 > tbBytes.Length) break;
                    var handlerMapRva = BinaryPrimitives.ReadUInt32LittleEndian(tbBytes.AsSpan(tbPos));
                    tbPos += 4;
                    if (handlerMapRva == 0) continue;

                    var hBytes = ReadRvaBytes(stream, sections, handlerMapRva, 4096);
                    if (hBytes is null) continue;
                    var hPos = 0;
                    var hCount = ReadFh4Compressed(hBytes, ref hPos);
                    if (hCount == 0 || hCount > 64) continue;

                    for (var j = 0; j < hCount; j++)
                    {
                        if (hPos >= hBytes.Length) break;
                        var hFlags = hBytes[hPos++];
                        if ((hFlags & 0x01) != 0) _ = ReadFh4Compressed(hBytes, ref hPos);
                        if ((hFlags & 0x02) != 0) hPos += 4;
                        if ((hFlags & 0x04) != 0) _ = ReadFh4Compressed(hBytes, ref hPos);
                        if (hPos + 4 > hBytes.Length) break;
                        var funcletRva = BinaryPrimitives.ReadUInt32LittleEndian(hBytes.AsSpan(hPos));
                        hPos += 4;

                        var contCount = (hFlags >>> 4) & 3;
                        var contVas = new List<ulong>(contCount);
                        for (var k = 0; k < contCount; k++)
                        {
                            if ((hFlags & 0x08) != 0)
                            {
                                if (hPos + 4 > hBytes.Length) break;
                                contVas.Add(imageBase + BinaryPrimitives.ReadUInt32LittleEndian(hBytes.AsSpan(hPos)));
                                hPos += 4;
                            }
                            else
                            {
                                contVas.Add(imageBase + rf.Begin + ReadFh4Compressed(hBytes, ref hPos));
                            }
                        }

                        AddFuncletRva(funcletRva, contVas);
                    }
                }
            }
        }
        catch (IndexOutOfRangeException)
        {
            return [];
        }
        catch (ArgumentOutOfRangeException)
        {
            return [];
        }

        return funclets
            .OrderBy(kv => kv.Key)
            .Select(kv => new CatchFuncletInfo(kv.Key, [.. kv.Value]))
            .ToList();
    }

    private static uint ReadFh4Compressed(byte[] bytes, ref int pos)
    {
        if (pos >= bytes.Length) throw new IndexOutOfRangeException("FH4 EOF");
        var low = bytes[pos] & 0xF;
        var len = Fh4CompressedLength[low];
        if (pos + len > bytes.Length) throw new IndexOutOfRangeException("FH4 truncated");

        // Pad short 1-3 byte values when pos + len < 4 (same bit-shift layout as MSVC FH4).
        uint raw;
        if (pos + len >= 4)
        {
            raw = BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(pos + len - 4));
        }
        else
        {
            Span<byte> tmp = stackalloc byte[4];
            bytes.AsSpan(0, pos + len).CopyTo(tmp[(4 - (pos + len))..]);
            raw = BinaryPrimitives.ReadUInt32LittleEndian(tmp);
        }

        pos += len;
        return raw >>> Fh4CompressedShift[low];
    }

    private static bool IsNegativeZero(double value) =>
        value == 0.0 && double.IsNegative(value);

    private static bool IsLikelyDouble(double d) =>
        double.IsFinite(d) && !IsNegativeZero(d) && Math.Abs(d) > 1e-12 && Math.Abs(d) < 1e12;

    private static string FormatFloatLiteral(float value)
    {
        if (float.IsInteger(value) && MathF.Abs(value) < 1e15f)
            return $"{value.ToString("0", CultureInfo.InvariantCulture)}.0f";
        return $"{value.ToString("G9", CultureInfo.InvariantCulture)}f";
    }

    private static string? FormatLikelyFloat32(float value)
    {
        if (!float.IsFinite(value)) return null;
        if (value == 0.0f && float.IsNegative(value)) return null;
        if (value != 0.0f && (MathF.Abs(value) < 1e-6f || MathF.Abs(value) > 1e9f)) return null;
        return FormatFloatLiteral(value);
    }

    private static string FormatDouble12(double value) =>
        value.ToString("G12", CultureInfo.InvariantCulture);
}
