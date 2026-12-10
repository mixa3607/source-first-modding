using System.Buffers.Binary;
using System.Text;
using System.Text.Json;
using K4os.Compression.LZ4;

namespace Sfm.Tools.Commands.Unity;

internal static class UnityShaderBlobParser
{
    private static readonly HashSet<string> StandardKeywords = new(StringComparer.Ordinal)
    {
        "FOG_LINEAR", "FOG_EXP", "FOG_EXP2",
        "INSTANCING_ON", "DOTS_INSTANCING_ON",
        "LIGHTMAP_ON", "DIRLIGHTMAP_COMBINED", "LIGHTMAP_SHADOW_MIXING",
        "SHADOWS_SHADOWMASK", "_MAIN_LIGHT_SHADOWS", "_MAIN_LIGHT_SHADOWS_CASCADE",
        "_ADDITIONAL_LIGHTS", "_ADDITIONAL_LIGHTS_VERTEX", "_ADDITIONAL_LIGHT_SHADOWS",
        "_SHADOWS_SOFT", "_SAMPLE_GI", "_SCREEN_SPACE_OCCLUSION",
        "_MIXED_LIGHTING_SUBTRACTIVE", "_CASTING_PUNCTUAL_LIGHT_SHADOW",
    };

    private static readonly string[] Pass0KeyBranches =
    [
        "_MAIN_LIGHT_SHADOWS",
        "LIGHTMAP_ON",
        "FOG_EXP2",
        "FOG_LINEAR",
        "_ADDITIONAL_LIGHTS",
    ];

    private ref struct BlobReader(ReadOnlySpan<byte> data, int pos = 0)
    {
        private readonly ReadOnlySpan<byte> _data = data;
        public int Position { get; private set; } = pos;
        public int Remaining => _data.Length - Position;

        public uint ReadU32()
        {
            var value = BinaryPrimitives.ReadUInt32LittleEndian(_data.Slice(Position, 4));
            Position += 4;
            return value;
        }

        public int ReadI32()
        {
            var value = BinaryPrimitives.ReadInt32LittleEndian(_data.Slice(Position, 4));
            Position += 4;
            return value;
        }

        public string ReadAlignedString()
        {
            var length = (int)ReadU32();
            var str = Encoding.UTF8.GetString(_data.Slice(Position, length));
            Position += (length + 3) & ~3;
            return str;
        }

        public ReadOnlySpan<byte> ReadAlignedBytes()
        {
            var length = (int)ReadU32();
            var slice = _data.Slice(Position, length);
            Position += (length + 3) & ~3;
            return slice;
        }
    }

    public static byte[] DecompressPlatformBlob(JsonElement shaderJson, int platformIndex = 0)
    {
        var raw = Convert.FromBase64String(shaderJson.GetProperty("m_CompressedBlob").GetString() ?? "");
        var offsets = shaderJson.GetProperty("m_Offsets")[platformIndex];
        var compLens = shaderJson.GetProperty("m_CompressedLengths")[platformIndex];
        var decompLens = shaderJson.GetProperty("m_DecompressedLengths")[platformIndex];

        var segCount = offsets.GetArrayLength();
        var totalSize = 0;
        for (var i = 0; i < segCount; i++)
            totalSize += decompLens[i].GetInt32();

        var result = new byte[totalSize];
        var dstPos = 0;
        for (var i = 0; i < segCount; i++)
        {
            var off = offsets[i].GetInt32();
            var clen = compLens[i].GetInt32();
            var dlen = decompLens[i].GetInt32();
            var decoded = LZ4Codec.Decode(raw, off, clen, result, dstPos, dlen);
            if (decoded != dlen)
                throw new InvalidDataException($"LZ4 segment {i} decoded {decoded} bytes, expected {dlen}.");
            dstPos += decoded;
        }

        return result;
    }

    public static ReadOnlySpan<byte> ReadBlobEntry(byte[] decompressed, int blobIndex)
    {
        var tableOffset = 4 + blobIndex * 12;
        var off = (int)BinaryPrimitives.ReadUInt32LittleEndian(decompressed.AsSpan(tableOffset, 4));
        var length = (int)BinaryPrimitives.ReadUInt32LittleEndian(decompressed.AsSpan(tableOffset + 4, 4));
        return decompressed.AsSpan(off, length);
    }

    public static ShaderSubProgramEntry ParseSubProgramEntry(ReadOnlySpan<byte> chunk)
    {
        var reader = new BlobReader(chunk);
        var version = reader.ReadU32();
        var programType = reader.ReadU32();
        _ = reader.ReadU32(); // statsAlu
        _ = reader.ReadU32(); // statsTex
        _ = reader.ReadU32(); // statsFlow
        _ = reader.ReadU32(); // tierOrFlags

        var gkwCount = (int)reader.ReadU32();
        var globalKeywords = new List<string>(gkwCount);
        for (var i = 0; i < gkwCount; i++)
            globalKeywords.Add(reader.ReadAlignedString());

        var lkwCount = (int)reader.ReadU32();
        var localKeywords = new List<string>(lkwCount);
        for (var i = 0; i < lkwCount; i++)
            localKeywords.Add(reader.ReadAlignedString());

        var code = reader.ReadAlignedBytes();
        var dxbc = ExtractDxbcBytes(code);
        var parameters = ParseParamsTail(chunk, reader.Position);

        return new ShaderSubProgramEntry(version, programType, globalKeywords, localKeywords, dxbc, parameters);
    }

    public static ShaderSubProgramParams ParseParamsTail(ReadOnlySpan<byte> chunk, int startPos)
    {
        var reader = new BlobReader(chunk, startPos);
        var result = new ShaderSubProgramParams();

        try
        {
            _ = reader.ReadU32(); // srcMap
            var chCount = (int)reader.ReadU32();
            for (var i = 0; i < chCount; i++)
                result.Channels.Add([reader.ReadI32(), reader.ReadI32()]);

            var cbCount = (int)reader.ReadU32();
            for (var i = 0; i < cbCount; i++)
            {
                var name = reader.ReadAlignedString();
                var size = reader.ReadI32();

                var fieldCount = (int)reader.ReadU32();
                var fields = new List<ShaderBufferField>(fieldCount);
                for (var f = 0; f < fieldCount; f++)
                {
                    var fname = reader.ReadAlignedString();
                    var ftype = reader.ReadI32();
                    var rows = reader.ReadI32();
                    var cols = reader.ReadI32();
                    var arraySize = reader.ReadI32();
                    _ = reader.ReadI32(); // unknown flag
                    var offset = reader.ReadI32();
                    fields.Add(new ShaderBufferField(
                        fname, offset, (offset / 16).ToString(), (offset % 16) / 4, rows, cols, arraySize, ftype));
                }

                var matrixCount = (int)reader.ReadU32();
                var matrices = new List<ShaderMatrixField>(matrixCount);
                for (var m = 0; m < matrixCount; m++)
                {
                    var mname = reader.ReadAlignedString();
                    _ = reader.ReadI32(); // matrix type
                    var rows = reader.ReadI32();
                    var cols = reader.ReadI32();
                    var arraySize = reader.ReadI32();
                    _ = reader.ReadI32(); // unknown flag
                    var offset = reader.ReadI32();
                    matrices.Add(new ShaderMatrixField(
                        mname, offset, (offset / 16).ToString(), rows, cols, arraySize));
                }

                if (!string.IsNullOrEmpty(name) || fields.Count > 0 || matrices.Count > 0)
                    result.ConstantBuffers.Add(new ShaderConstantBuffer(name, size, fields, matrices));
            }

            if (reader.Remaining >= 4)
            {
                var bindCount = (int)reader.ReadU32();
                for (var i = 0; i < bindCount; i++)
                {
                    var bname = reader.ReadAlignedString();
                    var bkind = reader.ReadI32();
                    switch (bkind)
                    {
                        case 0:
                            result.Textures.Add(new ShaderTextureBinding(
                                bname, reader.ReadI32(), reader.ReadI32(), reader.ReadI32()));
                            break;
                        case 1:
                            result.CbBindings.Add(new ShaderCbBinding(bname, reader.ReadI32()));
                            _ = reader.ReadI32();
                            break;
                        case 2:
                            result.Buffers.Add(new ShaderSlotBinding(bname, reader.ReadI32()));
                            _ = reader.ReadI32();
                            break;
                        case 3:
                            result.Uavs.Add(new ShaderSlotBinding(bname, reader.ReadI32()));
                            _ = reader.ReadI32();
                            break;
                        default:
                            result.ParseNote = $"Stopped at unknown binding kind={bkind} name={bname}";
                            return result;
                    }
                }
            }
        }
        catch (Exception ex)
        {
            result.ParseError = $"{ex.GetType().Name}: {ex.Message} (at pos={reader.Position}/{chunk.Length})";
        }

        return result;
    }

    public static List<string[]> AnalyzeCoOccurringKeywords(
        JsonElement passElement,
        Dictionary<int, string> invNameIndices)
    {
        var pairs = new HashSet<(string First, string Second)>();

        foreach (var progKey in new[] { "m_ProgVertex", "m_ProgFragment" })
        {
            if (!passElement.TryGetProperty(progKey, out var prog) ||
                !prog.TryGetProperty("m_SubPrograms", out var subProgs) ||
                subProgs.ValueKind != JsonValueKind.Array)
            {
                continue;
            }

            foreach (var sp in subProgs.EnumerateArray())
            {
                var kws = ResolveSubProgramKeywords(sp, invNameIndices);
                for (var i = 0; i < kws.Count; i++)
                {
                    for (var j = i + 1; j < kws.Count; j++)
                        pairs.Add((kws[i], kws[j]));
                }
            }
        }

        return pairs
            .OrderBy(p => p.First, StringComparer.Ordinal)
            .ThenBy(p => p.Second, StringComparer.Ordinal)
            .Select(p => new[] { p.First, p.Second })
            .ToList();
    }

    public static List<(string Tag, JsonElement SubProgram)> PickVariants(
        JsonElement subPrograms,
        Dictionary<int, string> invNameIndices,
        int passIndex)
    {
        var picked = new List<(string Tag, JsonElement SubProgram)>();
        if (subPrograms.ValueKind != JsonValueKind.Array || subPrograms.GetArrayLength() == 0)
            return picked;

        var seenBlobs = new HashSet<int>();

        void AddIfNew(string tag, JsonElement sp)
        {
            var blobIndex = sp.GetProperty("m_BlobIndex").GetInt32();
            if (seenBlobs.Add(blobIndex))
                picked.Add((tag, sp));
        }

        // 1. Base variant + every custom feature keyword combination (minimal total keywords).
        var byFeature = new Dictionary<string, (string[] Feats, int TotalCount, JsonElement SubProgram)>(
            StringComparer.Ordinal);

        foreach (var sp in subPrograms.EnumerateArray())
        {
            var kws = ResolveSubProgramKeywords(sp, invNameIndices);
            var feats = kws.Where(k => !StandardKeywords.Contains(k)).ToArray();
            var key = string.Join('\0', feats);
            if (!byFeature.TryGetValue(key, out var prev) || kws.Count < prev.TotalCount)
                byFeature[key] = (feats, kws.Count, sp);
        }

        foreach (var (_, entry) in byFeature
                     .OrderBy(kv => kv.Value.Feats.Length)
                     .ThenBy(kv => kv.Key, StringComparer.Ordinal))
        {
            var tag = entry.Feats.Length == 0 ? "base" : "feat_" + string.Join("__", entry.Feats);
            AddIfNew(tag, entry.SubProgram);
        }

        // 2. On Pass 0, extract isolated minimal variants for key URP branches.
        if (passIndex == 0)
        {
            foreach (var targetKw in Pass0KeyBranches)
            {
                (int Penalty, JsonElement SubProgram)? best = null;
                foreach (var sp in subPrograms.EnumerateArray())
                {
                    var kws = ResolveSubProgramKeywords(sp, invNameIndices);
                    if (!kws.Contains(targetKw))
                        continue;

                    var penalty = (kws.Contains("INSTANCING_ON") ? 10 : 0) +
                                  (kws.Contains("DOTS_INSTANCING_ON") ? 5 : 0) +
                                  kws.Count;
                    if (best is null || penalty < best.Value.Penalty)
                        best = (penalty, sp);
                }

                if (best is not null)
                    AddIfNew($"kw_{targetKw}", best.Value.SubProgram);
            }
        }

        return picked;
    }

    private static byte[] ExtractDxbcBytes(ReadOnlySpan<byte> code)
    {
        var dxbcPos = code.IndexOf("DXBC"u8);
        if (dxbcPos < 0 || dxbcPos + 28 > code.Length)
            return [];

        var dxbcSize = (int)BinaryPrimitives.ReadUInt32LittleEndian(code.Slice(dxbcPos + 24, 4));
        if (dxbcSize <= 0 || dxbcPos + dxbcSize > code.Length)
            return [];

        return code.Slice(dxbcPos, dxbcSize).ToArray();
    }

    private static List<string> ResolveSubProgramKeywords(
        JsonElement subProgram,
        Dictionary<int, string> invNameIndices)
    {
        var set = new SortedSet<string>(StringComparer.Ordinal);
        foreach (var field in new[] { "m_GlobalKeywordIndices", "m_LocalKeywordIndices" })
        {
            if (!subProgram.TryGetProperty(field, out var arr) || arr.ValueKind != JsonValueKind.Array)
                continue;

            foreach (var item in arr.EnumerateArray())
            {
                var idx = item.GetInt32();
                set.Add(invNameIndices.TryGetValue(idx, out var name) ? name : $"kw_{idx}");
            }
        }

        return set.ToList();
    }
}
