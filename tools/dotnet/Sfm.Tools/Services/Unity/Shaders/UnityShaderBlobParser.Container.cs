using System.Buffers.Binary;
using System.Text.Json;
using K4os.Compression.LZ4;

namespace Sfm.Tools.Services.Unity.Shaders;

internal readonly record struct ShaderPlatformBlob(byte[][] Segments, bool IsLegacy8ByteTable);

internal static partial class UnityShaderBlobParser
{
    private const int D3D11PlatformId = 4;

    public static int FindD3D11PlatformIndex(JsonElement shaderJson)
    {
        if (shaderJson.TryGetProperty("m_Platforms", out var platforms) &&
            platforms.ValueKind == JsonValueKind.Array)
        {
            var idx = 0;
            foreach (var p in platforms.EnumerateArray())
            {
                if (p.ValueKind == JsonValueKind.Number && p.GetInt32() == D3D11PlatformId)
                    return idx;
                idx++;
            }
        }

        return 0;
    }

    public static ShaderPlatformBlob DecompressPlatformBlob(JsonElement shaderJson, int? platformIndex = null)
    {
        var pi = platformIndex ?? FindD3D11PlatformIndex(shaderJson);
        var offsetsArr = shaderJson.GetProperty("m_Offsets");
        var compLensArr = shaderJson.GetProperty("m_CompressedLengths");
        var decompLensArr = shaderJson.GetProperty("m_DecompressedLengths");

        if (offsetsArr.ValueKind != JsonValueKind.Array || offsetsArr.GetArrayLength() == 0)
            return new ShaderPlatformBlob([], false);

        if (pi < 0 ||
            pi >= offsetsArr.GetArrayLength() ||
            compLensArr.ValueKind != JsonValueKind.Array ||
            pi >= compLensArr.GetArrayLength() ||
            decompLensArr.ValueKind != JsonValueKind.Array ||
            pi >= decompLensArr.GetArrayLength())
        {
            throw new InvalidDataException($"Shader platform index {pi} is out of bounds for blob offset tables.");
        }

        var raw = Convert.FromBase64String(shaderJson.GetProperty("m_CompressedBlob").GetString() ?? "");
        var offsets = offsetsArr[pi];
        var compLens = compLensArr[pi];
        var decompLens = decompLensArr[pi];

        if (offsets.ValueKind == JsonValueKind.Number)
        {
            if (compLens.ValueKind != JsonValueKind.Number || decompLens.ValueKind != JsonValueKind.Number)
                throw new InvalidDataException($"Shader platform {pi} has mismatched scalar/array blob metadata.");
            var seg = DecodeLz4Segment(raw, offsets.GetInt32(), compLens.GetInt32(), decompLens.GetInt32(), 0);
            return new ShaderPlatformBlob([seg], true);
        }

        if (offsets.ValueKind != JsonValueKind.Array ||
            compLens.ValueKind != JsonValueKind.Array ||
            decompLens.ValueKind != JsonValueKind.Array)
        {
            throw new InvalidDataException($"Shader platform {pi} has invalid segment metadata.");
        }

        var segCount = offsets.GetArrayLength();
        if (compLens.GetArrayLength() != segCount || decompLens.GetArrayLength() != segCount)
            throw new InvalidDataException($"Shader platform {pi} segment count mismatch.");

        var segments = new byte[segCount][];
        for (var i = 0; i < segCount; i++)
            segments[i] = DecodeLz4Segment(raw, offsets[i].GetInt32(), compLens[i].GetInt32(), decompLens[i].GetInt32(), i);
        return new ShaderPlatformBlob(segments, false);
    }

    private static byte[] DecodeLz4Segment(byte[] raw, int off, int clen, int dlen, int segIdx)
    {
        if (dlen == 0 && clen == 0)
            return [];

        if (off < 0 || clen < 0 || dlen < 0 || (long)off + clen > raw.Length)
        {
            throw new InvalidDataException(
                $"LZ4 segment {segIdx} bounds invalid (off={off}, clen={clen}, dlen={dlen}, raw={raw.Length}).");
        }

        var segment = new byte[dlen];
        var decoded = LZ4Codec.Decode(raw, off, clen, segment, 0, dlen);
        if (decoded != dlen)
            throw new InvalidDataException($"LZ4 segment {segIdx} decoded {decoded} bytes, expected {dlen}.");
        return segment;
    }

    public static ReadOnlySpan<byte> ReadBlobEntry(ShaderPlatformBlob blob, int blobIndex)
    {
        var segments = blob.Segments;
        if (segments.Length == 0 || segments[0].Length < 4)
            throw new InvalidDataException("Shader platform blob contains no segments.");

        var table = segments[0].AsSpan();
        var entryCount = BinaryPrimitives.ReadUInt32LittleEndian(table.Slice(0, 4));
        var stride = blob.IsLegacy8ByteTable ? 8 : 12;
        var tableOffset = 4L + (long)blobIndex * stride;
        if (blobIndex < 0 || (uint)blobIndex >= entryCount || tableOffset + stride > table.Length)
        {
            throw new InvalidDataException(
                $"Shader blobIndex {blobIndex} is out of bounds (entries={entryCount}, table size={table.Length}).");
        }

        var offsetInt = (int)tableOffset;
        var off = BinaryPrimitives.ReadUInt32LittleEndian(table.Slice(offsetInt, 4));
        var length = BinaryPrimitives.ReadUInt32LittleEndian(table.Slice(offsetInt + 4, 4));
        var segIdx = blob.IsLegacy8ByteTable ? 0u : BinaryPrimitives.ReadUInt32LittleEndian(table.Slice(offsetInt + 8, 4));
        if (segIdx < (uint)segments.Length &&
            off <= int.MaxValue &&
            length <= int.MaxValue &&
            (long)off + length <= segments[segIdx].Length)
        {
            return segments[segIdx].AsSpan((int)off, (int)length);
        }

        throw new InvalidDataException(
            $"Shader blob entry {blobIndex} (seg={segIdx}, off={off}, len={length}) exceeds decompressed segment bounds.");
    }
}
