using System.Buffers.Binary;
using System.Collections.Immutable;
using System.Reflection.PortableExecutable;
using System.Text;
using Sfm.UnityShaderCompiler.Wire;

namespace Sfm.UnityShaderCompiler.Protocols;

public enum UscProtocolKind
{
    AsciiV1,
    Binary32,
    Binary64,
}

public sealed record UscDetectedProtocol(
    UscProtocolKind Kind,
    int PlatformCount,
    bool HasCachingPreprocessor = false,
    bool HasPreprocessDefines = false,
    bool HasKeywordsPrunedAndUsed = false,
    bool HasCompileShaderName = false,
    bool Has64BitCompileFlags = false,
    bool HasCompileInjectedCodeAndToolchain = false,
    bool UseV6BindingTuples = false,
    bool HasPreprocessCompute = false,
    bool HasComputeForceDxcFxc = false,
    bool HasComputeDynamicKeywords = false,
    bool HasComputeNotSuitedForDynamic = false);

/// <summary>
/// Auto-detects the exact wire protocol of a <c>UnityShaderCompiler.exe</c> binary directly
/// from its PE sections (.rdata format strings, platform pointer table, and .text RIP-relative xrefs),
/// avoiding fragile Unity version-number heuristics that break across LTS backports.
/// </summary>
public static class UscBinaryDetector
{
    private static readonly byte[] MarkerAsciiMagicError = "Protocol error - failed to read correct magic number"u8.ToArray();
    private static readonly byte[] MarkerReadUInt64 = "Failed to read UInt64"u8.ToArray();
    private static readonly byte[] MarkerCachingPp = " cachingPP="u8.ToArray();
    private static readonly byte[] MarkerSnip64Flags = "snip: %i %i %i %i %llu"u8.ToArray();
    private static readonly byte[] MarkerKeywordsPruned = "keywordsPruned:"u8.ToArray();
    private static readonly byte[] MarkerPreprocessDefines = " defines="u8.ToArray();
    private static readonly byte[] MarkerCompileToolchain = " toolchain="u8.ToArray();
    private static readonly byte[] MarkerV6Bindings = "cbbind: %s %s"u8.ToArray();
    private static readonly byte[] MarkerPreprocessCompute = "Cmd: preprocessCompute"u8.ToArray();
    private static readonly byte[] MarkerComputeForceDxcFxc = " forceDXC="u8.ToArray();
    private static readonly byte[] MarkerComputeDynamicKeywords = "computeKeywordsDynamic:"u8.ToArray();
    private static readonly byte[] MarkerComputeNotSuitedForDynamic = "computeKeywordsNotSuitedForDynamic:"u8.ToArray();
    private static readonly byte[] MarkerNameLogToken = "\0 name=\0"u8.ToArray();
    private static readonly byte[] MarkerOpenGl = "\0opengl\0"u8.ToArray();
    private static readonly byte[] MarkerD3D9 = "\0d3d9\0"u8.ToArray();

    public static UscDetectedProtocol Detect(string uscExePath) =>
        Detect(File.ReadAllBytes(uscExePath));

    public static UscDetectedProtocol Detect(byte[] peBytes)
    {
        using var stream = new MemoryStream(peBytes, writable: false);
        using var peReader = new PEReader(stream);
        var peHeaders = peReader.PEHeaders;
        var peHeader = peHeaders.PEHeader
            ?? throw new InvalidDataException("UnityShaderCompiler.exe is missing a valid PE header.");

        var span = peBytes.AsSpan();
        var sections = peHeaders.SectionHeaders;
        var platformCount = DetectPlatformCount(span, peHeader.ImageBase, peHeaders, sections)
            ?? throw new InvalidDataException("Unable to detect ShaderCompilerPlatform table in UnityShaderCompiler.exe.");

        if (span.IndexOf(MarkerAsciiMagicError) >= 0)
            return new UscDetectedProtocol(UscProtocolKind.AsciiV1, platformCount);

        var hasPreprocessCompute = span.IndexOf(MarkerPreprocessCompute) >= 0;
        var hasComputeForceDxcFxc = span.IndexOf(MarkerComputeForceDxcFxc) >= 0;
        var hasComputeDynamicKeywords = span.IndexOf(MarkerComputeDynamicKeywords) >= 0;
        var hasComputeNotSuitedForDynamic = span.IndexOf(MarkerComputeNotSuitedForDynamic) >= 0;

        if (span.IndexOf(MarkerReadUInt64) < 0)
        {
            return new UscDetectedProtocol(
                UscProtocolKind.Binary32,
                platformCount,
                HasCachingPreprocessor: span.IndexOf(MarkerCachingPp) >= 0,
                HasPreprocessCompute: hasPreprocessCompute,
                HasComputeForceDxcFxc: hasComputeForceDxcFxc,
                HasComputeDynamicKeywords: hasComputeDynamicKeywords,
                HasComputeNotSuitedForDynamic: hasComputeNotSuitedForDynamic);
        }

        var nameTokenOffset = span.IndexOf(MarkerNameLogToken);
        var hasCompileShaderName = false;
        if (nameTokenOffset >= 0 && TryFileOffsetToRva(nameTokenOffset + 1, sections, out var nameRva))
            hasCompileShaderName = CountRipRelativeLeaRefs(span, sections, nameRva) >= 2;

        return new UscDetectedProtocol(
            UscProtocolKind.Binary64,
            platformCount,
            HasPreprocessDefines: span.IndexOf(MarkerPreprocessDefines) >= 0,
            HasKeywordsPrunedAndUsed: span.IndexOf(MarkerKeywordsPruned) >= 0,
            HasCompileShaderName: hasCompileShaderName,
            Has64BitCompileFlags: span.IndexOf(MarkerSnip64Flags) >= 0,
            HasCompileInjectedCodeAndToolchain: span.IndexOf(MarkerCompileToolchain) >= 0,
            UseV6BindingTuples: span.IndexOf(MarkerV6Bindings) >= 0,
            HasPreprocessCompute: hasPreprocessCompute,
            HasComputeForceDxcFxc: hasComputeForceDxcFxc,
            HasComputeDynamicKeywords: hasComputeDynamicKeywords,
            HasComputeNotSuitedForDynamic: hasComputeNotSuitedForDynamic);
    }

    internal static IUscProtocol CreateProtocol(UscDetectedProtocol detected, UscSocketChannel channel)
    {
        IUscWire wire = detected.Kind == UscProtocolKind.AsciiV1
            ? new AsciiUscWire(channel)
            : new BinaryUscWire(channel);
        return new UscProtocol(wire, detected);
    }

    private static int? DetectPlatformCount(
        ReadOnlySpan<byte> peBytes,
        ulong imageBase,
        PEHeaders peHeaders,
        ImmutableArray<SectionHeader> sections)
    {
        var openGlVas = CollectStringVas(peBytes, MarkerOpenGl, imageBase, sections);
        var d3d9Vas = CollectStringVas(peBytes, MarkerD3D9, imageBase, sections);
        if (openGlVas.Count == 0 || d3d9Vas.Count == 0)
            return null;

        Span<byte> pairPattern = stackalloc byte[16];
        foreach (var vaOpenGl in openGlVas)
        {
            BinaryPrimitives.WriteUInt64LittleEndian(pairPattern[..8], vaOpenGl);
            foreach (var vaD3d9 in d3d9Vas)
            {
                BinaryPrimitives.WriteUInt64LittleEndian(pairPattern[8..16], vaD3d9);

                var searchStart = 0;
                while (searchStart < peBytes.Length)
                {
                    var rel = peBytes[searchStart..].IndexOf(pairPattern);
                    if (rel < 0)
                        break;

                    var tableOffset = searchStart + rel;
                    searchStart = tableOffset + 8;
                    if ((tableOffset & 7) != 0)
                        continue;

                    var count = CountPlatformEntries(peBytes, tableOffset, imageBase, peHeaders, sections);
                    if (count >= 15)
                        return count;
                }
            }
        }

        return null;
    }

    private static int CountPlatformEntries(
        ReadOnlySpan<byte> peBytes,
        int tableOffset,
        ulong imageBase,
        PEHeaders peHeaders,
        ImmutableArray<SectionHeader> sections)
    {
        var count = 0;
        var sawXbox360 = false;
        for (var offset = tableOffset; offset + 8 <= peBytes.Length; offset += 8)
        {
            var va = BinaryPrimitives.ReadUInt64LittleEndian(peBytes.Slice(offset, 8));
            var name = TryReadAsciiStringAtVa(peBytes, va, imageBase, peHeaders, sections);
            if (name is null || !IsPlatformIdentifier(name))
                break;

            if (count == 2 && name == "xbox360")
                sawXbox360 = true;
            count++;
        }

        return sawXbox360 ? count : 0;
    }

    private static bool IsPlatformIdentifier(string name)
    {
        if (name.Length == 0 || !char.IsAsciiLetterLower(name[0]))
            return false;

        foreach (var c in name)
        {
            if (!char.IsAsciiLetterLower(c) && !char.IsAsciiDigit(c) && c != '_')
                return false;
        }

        return true;
    }

    private static List<ulong> CollectStringVas(
        ReadOnlySpan<byte> peBytes,
        ReadOnlySpan<byte> nulFramedNeedle,
        ulong imageBase,
        ImmutableArray<SectionHeader> sections)
    {
        var result = new List<ulong>();
        var pos = 0;
        while (pos < peBytes.Length)
        {
            var rel = peBytes[pos..].IndexOf(nulFramedNeedle);
            if (rel < 0)
                break;

            var stringStart = pos + rel + 1;
            if (TryFileOffsetToRva(stringStart, sections, out var rva))
                result.Add(imageBase + rva);

            pos = stringStart;
        }

        return result;
    }

    private static string? TryReadAsciiStringAtVa(
        ReadOnlySpan<byte> peBytes,
        ulong va,
        ulong imageBase,
        PEHeaders peHeaders,
        ImmutableArray<SectionHeader> sections)
    {
        if (va < imageBase || va - imageBase > int.MaxValue)
            return null;

        var rva = (int)(va - imageBase);
        var secIndex = peHeaders.GetContainingSectionIndex(rva);
        if (secIndex < 0)
            return null;

        var sec = sections[secIndex];
        var relOffset = rva - sec.VirtualAddress;
        if (relOffset < 0 || relOffset >= sec.SizeOfRawData)
            return null;

        var fileOffset = sec.PointerToRawData + relOffset;
        if (fileOffset < 0 || fileOffset >= peBytes.Length)
            return null;

        var maxLen = Math.Min(64, peBytes.Length - fileOffset);
        var slice = peBytes.Slice(fileOffset, maxLen);
        var nul = slice.IndexOf((byte)0);
        if (nul <= 0)
            return null;

        var raw = slice[..nul];
        foreach (var b in raw)
        {
            if (b is < 0x20 or >= 0x7F)
                return null;
        }

        return Encoding.ASCII.GetString(raw);
    }

    private static bool TryFileOffsetToRva(int fileOffset, ImmutableArray<SectionHeader> sections, out uint rva)
    {
        foreach (var sec in sections)
        {
            if (fileOffset >= sec.PointerToRawData && fileOffset < sec.PointerToRawData + sec.SizeOfRawData)
            {
                rva = (uint)(sec.VirtualAddress + (fileOffset - sec.PointerToRawData));
                return true;
            }
        }

        rva = 0;
        return false;
    }

    private static int CountRipRelativeLeaRefs(
        ReadOnlySpan<byte> peBytes,
        ImmutableArray<SectionHeader> sections,
        uint targetRva)
    {
        var hits = 0;
        foreach (var sec in sections)
        {
            if ((sec.SectionCharacteristics & SectionCharacteristics.MemExecute) == 0)
                continue;

            var rawStart = sec.PointerToRawData;
            var rawEnd = Math.Min(peBytes.Length, rawStart + sec.SizeOfRawData);
            var code = peBytes[rawStart..rawEnd];
            var secVaddr = (long)sec.VirtualAddress;

            for (var i = 0; i <= code.Length - 7; i++)
            {
                var rex = code[i];
                if (rex is not (0x48 or 0x4C))
                    continue;
                if (code[i + 1] != 0x8D || (code[i + 2] & 0xC7) != 0x05)
                    continue;

                var disp = BinaryPrimitives.ReadInt32LittleEndian(code.Slice(i + 3, 4));
                var target = secVaddr + i + 7 + disp;
                if (target == targetRva)
                    hits++;
            }
        }

        return hits;
    }
}
