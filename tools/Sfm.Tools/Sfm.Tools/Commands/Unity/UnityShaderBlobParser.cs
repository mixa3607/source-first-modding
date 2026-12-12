using System.Buffers.Binary;
using System.Text;
using System.Text.Json;
using K4os.Compression.LZ4;

namespace Sfm.Tools.Commands.Unity;

internal readonly record struct ShaderSubProgramRef(JsonElement Element, int? ParameterBlobIndex);

internal static class UnityShaderBlobParser
{
    private const uint Unity2021SubProgramVersion = 202012090;
    private const int D3D11PlatformId = 4;
    private static readonly HashSet<string> StandardKeywords = new(StringComparer.Ordinal)
    {
        "FOG_LINEAR", "FOG_EXP", "FOG_EXP2",
        "INSTANCING_ON", "DOTS_INSTANCING_ON",
        "STEREO_INSTANCING_ON", "UNITY_SINGLE_PASS_STEREO",
        "STEREO_MULTIVIEW_ON", "STEREO_CUBEMAP_RENDER_ON",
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

    public static byte[][] DecompressPlatformBlobSegments(JsonElement shaderJson, int? platformIndex = null)
    {
        var pi = platformIndex ?? FindD3D11PlatformIndex(shaderJson);
        var raw = Convert.FromBase64String(shaderJson.GetProperty("m_CompressedBlob").GetString() ?? "");
        var offsets = shaderJson.GetProperty("m_Offsets")[pi];
        var compLens = shaderJson.GetProperty("m_CompressedLengths")[pi];
        var decompLens = shaderJson.GetProperty("m_DecompressedLengths")[pi];

        var segCount = offsets.GetArrayLength();
        var segments = new byte[segCount][];
        for (var i = 0; i < segCount; i++)
        {
            var off = offsets[i].GetInt32();
            var clen = compLens[i].GetInt32();
            var dlen = decompLens[i].GetInt32();
            var segment = new byte[dlen];
            var decoded = LZ4Codec.Decode(raw, off, clen, segment, 0, dlen);
            if (decoded != dlen)
                throw new InvalidDataException($"LZ4 segment {i} decoded {decoded} bytes, expected {dlen}.");
            segments[i] = segment;
        }

        return segments;
    }

    public static ReadOnlySpan<byte> ReadBlobEntry(byte[][] segments, int blobIndex)
    {
        var tableOffset = 4 + blobIndex * 12;
        var table = segments[0].AsSpan();
        var off = (int)BinaryPrimitives.ReadUInt32LittleEndian(table.Slice(tableOffset, 4));
        var length = (int)BinaryPrimitives.ReadUInt32LittleEndian(table.Slice(tableOffset + 4, 4));
        var segIdx = (int)BinaryPrimitives.ReadUInt32LittleEndian(table.Slice(tableOffset + 8, 4));
        if (segIdx >= 0 && segIdx < segments.Length && off >= 0 && off + length <= segments[segIdx].Length)
            return segments[segIdx].AsSpan(off, length);

        return segments[0].AsSpan(off, length);
    }

    public static List<ShaderSubProgramRef> GetSubPrograms(JsonElement progElement)
    {
        var list = new List<ShaderSubProgramRef>();

        if (progElement.TryGetProperty("m_SubPrograms", out var legacy) &&
            legacy.ValueKind == JsonValueKind.Array &&
            legacy.GetArrayLength() > 0)
        {
            foreach (var sp in legacy.EnumerateArray())
                list.Add(new ShaderSubProgramRef(sp, null));
            return list;
        }

        if (!progElement.TryGetProperty("m_PlayerSubPrograms", out var tiers) ||
            tiers.ValueKind != JsonValueKind.Array)
        {
            return list;
        }

        var hasParamBlobs = progElement.TryGetProperty("m_ParameterBlobIndices", out var paramTiers) &&
                            paramTiers.ValueKind == JsonValueKind.Array;

        // Unity 2021.2+ stores per-tier subprogram arrays (tier 3 = D3D11 desktop).
        // Prefer the highest tier containing D3D11 GPU program types (14..21); fall back to any non-empty tier.
        for (var d3d11Only = 0; d3d11Only < 2; d3d11Only++)
        {
            var requireD3D11 = d3d11Only == 0;
            for (var tierIdx = tiers.GetArrayLength() - 1; tierIdx >= 0; tierIdx--)
            {
                var tier = tiers[tierIdx];
                if (tier.ValueKind != JsonValueKind.Array || tier.GetArrayLength() == 0)
                    continue;

                var hasTierParamBlobs = hasParamBlobs &&
                                        tierIdx < paramTiers.GetArrayLength() &&
                                        paramTiers[tierIdx].ValueKind == JsonValueKind.Array;
                var tierParamBlobs = hasTierParamBlobs ? paramTiers[tierIdx] : default;

                var spIdx = 0;
                foreach (var sp in tier.EnumerateArray())
                {
                    if (!requireD3D11 || IsD3D11GpuProgramType(sp))
                    {
                        int? paramBlobIndex = hasTierParamBlobs && spIdx < tierParamBlobs.GetArrayLength()
                            ? tierParamBlobs[spIdx].GetInt32()
                            : null;
                        list.Add(new ShaderSubProgramRef(sp, paramBlobIndex));
                    }

                    spIdx++;
                }

                if (list.Count > 0)
                    return list;
            }
        }

        return list;
    }

    private static bool IsD3D11GpuProgramType(JsonElement subProgram)
    {
        if (!subProgram.TryGetProperty("m_GpuProgramType", out var gpuProp) ||
            gpuProp.ValueKind != JsonValueKind.Number)
        {
            return true;
        }

        var gpuType = gpuProp.GetInt32();
        return gpuType is >= 14 and <= 21;
    }

    public static ShaderSubProgramEntry ParseSubProgramEntry(
        ReadOnlySpan<byte> chunk,
        ReadOnlySpan<byte> paramBlob = default,
        JsonElement? commonParameters = null,
        Dictionary<int, string>? invNameIndices = null)
    {
        var reader = new BlobReader(chunk);
        var version = reader.ReadU32();
        var programType = reader.ReadU32();
        _ = reader.ReadU32(); // statsAlu
        _ = reader.ReadU32(); // statsTex
        _ = reader.ReadU32(); // statsFlow
        _ = reader.ReadU32(); // tierOrFlags

        if (version >= Unity2021SubProgramVersion)
        {
            var kwCount = (int)reader.ReadU32();
            var keywords = new List<string>(kwCount);
            for (var i = 0; i < kwCount; i++)
                keywords.Add(reader.ReadAlignedString());

            var code2021 = reader.ReadAlignedBytes();
            var dxbc2021 = ExtractDxbcBytes(code2021);
            var parameters2021 = new ShaderSubProgramParams();

            ParseChannelsTail(chunk, reader.Position, parameters2021);
            if (commonParameters is { ValueKind: JsonValueKind.Object } common && invNameIndices is not null)
                MergeCommonParameters(common, invNameIndices, parameters2021);
            if (!paramBlob.IsEmpty)
                MergeParameterBlob2021(paramBlob, parameters2021);

            return new ShaderSubProgramEntry(version, programType, keywords, [], dxbc2021, parameters2021);
        }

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

    private static void ParseChannelsTail(ReadOnlySpan<byte> chunk, int startPos, ShaderSubProgramParams result)
    {
        var reader = new BlobReader(chunk, startPos);
        if (reader.Remaining < 8)
            return;

        try
        {
            _ = reader.ReadU32(); // srcMap
            var chCount = (int)reader.ReadU32();
            for (var i = 0; i < chCount && reader.Remaining >= 8; i++)
                result.Channels.Add([reader.ReadI32(), reader.ReadI32()]);
        }
        catch (Exception ex)
        {
            result.ParseError = $"{ex.GetType().Name}: {ex.Message} (at channel pos={reader.Position}/{chunk.Length})";
        }
    }

    private static void MergeParameterBlob2021(ReadOnlySpan<byte> paramBlob, ShaderSubProgramParams result)
    {
        var reader = new BlobReader(paramBlob);
        try
        {
            _ = reader.ReadU32(); // version
            var cbCount = (int)reader.ReadU32();
            for (var i = 0; i < cbCount; i++)
            {
                var name = reader.ReadAlignedString();
                var size = reader.ReadI32();

                var fieldCount = (int)reader.ReadU32();
                var fields = new List<ShaderBufferField>(fieldCount);
                var matrices = new List<ShaderMatrixField>();
                for (var f = 0; f < fieldCount; f++)
                {
                    var fname = reader.ReadAlignedString();
                    var ftype = reader.ReadI32();
                    var rows = reader.ReadI32();
                    var cols = reader.ReadI32();
                    var arraySize = reader.ReadI32();
                    _ = reader.ReadI32(); // unknown flag
                    var offset = reader.ReadI32();
                    if (rows > 1)
                    {
                        matrices.Add(new ShaderMatrixField(
                            fname, offset, (offset / 16).ToString(), rows, cols, arraySize));
                    }
                    else
                    {
                        fields.Add(new ShaderBufferField(
                            fname, offset, (offset / 16).ToString(), (offset % 16) / 4, rows, cols, arraySize, ftype));
                    }
                }

                var structCount = (int)reader.ReadU32();
                for (var s = 0; s < structCount; s++)
                {
                    var structName = reader.ReadAlignedString();
                    var structOffset = reader.ReadI32();
                    _ = reader.ReadI32(); // structArraySize
                    _ = reader.ReadI32(); // structSize
                    var memberCount = (int)reader.ReadU32();
                    for (var m = 0; m < memberCount; m++)
                    {
                        var mname = reader.ReadAlignedString();
                        var mtype = reader.ReadI32();
                        var mrows = reader.ReadI32();
                        var mcols = reader.ReadI32();
                        var marraySize = reader.ReadI32();
                        _ = reader.ReadI32(); // unknown flag
                        var moffset = structOffset + reader.ReadI32();
                        var qualified = string.IsNullOrEmpty(structName) ? mname : $"{structName}.{mname}";
                        if (mrows > 1)
                        {
                            matrices.Add(new ShaderMatrixField(
                                qualified, moffset, (moffset / 16).ToString(), mrows, mcols, marraySize));
                        }
                        else
                        {
                            fields.Add(new ShaderBufferField(
                                qualified, moffset, (moffset / 16).ToString(), (moffset % 16) / 4, mrows, mcols, marraySize, mtype));
                        }
                    }
                }

                if (!string.IsNullOrEmpty(name) || fields.Count > 0 || matrices.Count > 0)
                    MergeConstantBuffer(result, name, size, fields, matrices);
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
                            AddUniqueTexture(result, new ShaderTextureBinding(
                                bname, reader.ReadI32(), reader.ReadI32(), reader.ReadI32()));
                            break;
                        case 1:
                            AddUniqueCbBinding(result, new ShaderCbBinding(bname, reader.ReadI32()));
                            _ = reader.ReadI32();
                            break;
                        case 2:
                            AddUniqueSlotBinding(result.Buffers, new ShaderSlotBinding(bname, reader.ReadI32()));
                            _ = reader.ReadI32();
                            break;
                        case 3:
                            AddUniqueSlotBinding(result.Uavs, new ShaderSlotBinding(bname, reader.ReadI32()));
                            _ = reader.ReadI32();
                            break;
                        case 4:
                            // Inline sampler binding (bindPoint, samplerFlags)
                            _ = reader.ReadI32();
                            _ = reader.ReadI32();
                            break;
                        default:
                            result.ParseNote = $"Stopped at unknown binding kind={bkind} name={bname}";
                            return;
                    }
                }
            }
        }
        catch (Exception ex)
        {
            result.ParseError = $"{ex.GetType().Name}: {ex.Message} (at paramBlob pos={reader.Position}/{paramBlob.Length})";
        }
    }

    private static void MergeCommonParameters(
        JsonElement common,
        Dictionary<int, string> invNameIndices,
        ShaderSubProgramParams result)
    {
        string ResolveName(JsonElement obj) =>
            obj.TryGetProperty("m_NameIndex", out var idx) &&
            idx.ValueKind == JsonValueKind.Number &&
            invNameIndices.TryGetValue(idx.GetInt32(), out var name)
                ? name
                : $"name_{idx}";

        if (common.TryGetProperty("m_ConstantBuffers", out var cbs) && cbs.ValueKind == JsonValueKind.Array)
        {
            foreach (var cb in cbs.EnumerateArray())
            {
                var name = ResolveName(cb);
                var size = cb.TryGetProperty("m_Size", out var s) ? s.GetInt32() : 0;
                var fields = new List<ShaderBufferField>();
                var matrices = new List<ShaderMatrixField>();

                if (cb.TryGetProperty("m_VectorParams", out var vecs) && vecs.ValueKind == JsonValueKind.Array)
                {
                    foreach (var v in vecs.EnumerateArray())
                    {
                        var offset = v.TryGetProperty("m_OffsetInConstantBuffer", out var o) ? o.GetInt32() : 0;
                        var dim = v.TryGetProperty("m_Dim", out var d) ? d.GetInt32() : 4;
                        var arraySize = v.TryGetProperty("m_ArraySize", out var a) ? a.GetInt32() : 0;
                        var type = v.TryGetProperty("m_Type", out var t) ? t.GetInt32() : 0;
                        fields.Add(new ShaderBufferField(
                            ResolveName(v), offset, (offset / 16).ToString(), (offset % 16) / 4, 1, dim, arraySize, type));
                    }
                }

                if (cb.TryGetProperty("m_MatrixParams", out var mats) && mats.ValueKind == JsonValueKind.Array)
                {
                    foreach (var m in mats.EnumerateArray())
                    {
                        var offset = m.TryGetProperty("m_OffsetInConstantBuffer", out var o) ? o.GetInt32() : 0;
                        var rows = m.TryGetProperty("m_RowCount", out var r) ? r.GetInt32() : 4;
                        var arraySize = m.TryGetProperty("m_ArraySize", out var a) ? a.GetInt32() : 0;
                        matrices.Add(new ShaderMatrixField(
                            ResolveName(m), offset, (offset / 16).ToString(), rows, 4, arraySize));
                    }
                }

                if (!string.IsNullOrEmpty(name) || fields.Count > 0 || matrices.Count > 0)
                    MergeConstantBuffer(result, name, size, fields, matrices);
            }
        }

        if (common.TryGetProperty("m_ConstantBufferBindings", out var cbBinds) && cbBinds.ValueKind == JsonValueKind.Array)
        {
            foreach (var b in cbBinds.EnumerateArray())
                AddUniqueCbBinding(result, new ShaderCbBinding(ResolveName(b), b.GetProperty("m_Index").GetInt32()));
        }

        if (common.TryGetProperty("m_TextureParams", out var texs) && texs.ValueKind == JsonValueKind.Array)
        {
            foreach (var t in texs.EnumerateArray())
            {
                var tSlot = t.TryGetProperty("m_Index", out var ti) ? ti.GetInt32() : 0;
                var sSlot = t.TryGetProperty("m_SamplerIndex", out var si) ? si.GetInt32() : 0;
                var dim = t.TryGetProperty("m_Dim", out var dm) ? dm.GetInt32() : 2;
                AddUniqueTexture(result, new ShaderTextureBinding(ResolveName(t), tSlot, sSlot, dim));
            }
        }

        if (common.TryGetProperty("m_BufferParams", out var bufs) && bufs.ValueKind == JsonValueKind.Array)
        {
            foreach (var b in bufs.EnumerateArray())
                AddUniqueSlotBinding(result.Buffers, new ShaderSlotBinding(ResolveName(b), b.GetProperty("m_Index").GetInt32()));
        }

        if (common.TryGetProperty("m_UAVParams", out var uavs) && uavs.ValueKind == JsonValueKind.Array)
        {
            foreach (var u in uavs.EnumerateArray())
                AddUniqueSlotBinding(result.Uavs, new ShaderSlotBinding(ResolveName(u), u.GetProperty("m_Index").GetInt32()));
        }
    }

    private static void MergeConstantBuffer(
        ShaderSubProgramParams result,
        string name,
        int size,
        List<ShaderBufferField> fields,
        List<ShaderMatrixField> matrices)
    {
        var existingIdx = result.ConstantBuffers.FindIndex(cb => string.Equals(cb.Name, name, StringComparison.Ordinal));
        if (existingIdx < 0)
        {
            result.ConstantBuffers.Add(new ShaderConstantBuffer(name, size, fields, matrices));
            return;
        }

        var existing = result.ConstantBuffers[existingIdx];
        foreach (var field in fields)
        {
            if (!existing.Fields.Any(f => string.Equals(f.Name, field.Name, StringComparison.Ordinal) && f.Offset == field.Offset))
                existing.Fields.Add(field);
        }

        foreach (var matrix in matrices)
        {
            if (!existing.Matrices.Any(m => string.Equals(m.Name, matrix.Name, StringComparison.Ordinal) && m.Offset == matrix.Offset))
                existing.Matrices.Add(matrix);
        }

        if (size > existing.Size)
            result.ConstantBuffers[existingIdx] = existing with { Size = size };
    }

    private static void AddUniqueTexture(ShaderSubProgramParams result, ShaderTextureBinding binding)
    {
        if (!result.Textures.Any(t => string.Equals(t.Name, binding.Name, StringComparison.Ordinal) && t.TSlot == binding.TSlot))
            result.Textures.Add(binding);
    }

    private static void AddUniqueCbBinding(ShaderSubProgramParams result, ShaderCbBinding binding)
    {
        if (!result.CbBindings.Any(b => string.Equals(b.Name, binding.Name, StringComparison.Ordinal) && b.CbSlot == binding.CbSlot))
            result.CbBindings.Add(binding);
    }

    private static void AddUniqueSlotBinding(List<ShaderSlotBinding> list, ShaderSlotBinding binding)
    {
        if (!list.Any(b => string.Equals(b.Name, binding.Name, StringComparison.Ordinal) && b.Slot == binding.Slot))
            list.Add(binding);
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

    public static Dictionary<int, string> ReadKeywordLookup(
        JsonElement parsedForm,
        Dictionary<int, string> invNameIndices)
    {
        if (parsedForm.TryGetProperty("m_KeywordNames", out var kwNames) &&
            kwNames.ValueKind == JsonValueKind.Array &&
            kwNames.GetArrayLength() > 0)
        {
            var dict = new Dictionary<int, string>(kwNames.GetArrayLength());
            var i = 0;
            foreach (var item in kwNames.EnumerateArray())
            {
                dict[i++] = item.GetString() ?? $"kw_{i - 1}";
            }

            return dict;
        }

        return invNameIndices;
    }

    public static List<string[]> AnalyzeCoOccurringKeywords(
        JsonElement passElement,
        Dictionary<int, string> keywordLookup)
    {
        var pairs = new HashSet<(string First, string Second)>();

        foreach (var progKey in new[] { "m_ProgVertex", "m_ProgFragment" })
        {
            if (!passElement.TryGetProperty(progKey, out var prog))
                continue;

            foreach (var sp in GetSubPrograms(prog))
            {
                var kws = ResolveSubProgramKeywords(sp.Element, keywordLookup);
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

    public static List<(string Tag, ShaderSubProgramRef SubProgram)> PickVariants(
        IReadOnlyList<ShaderSubProgramRef> subPrograms,
        Dictionary<int, string> invNameIndices,
        int passIndex)
    {
        var picked = new List<(string Tag, ShaderSubProgramRef SubProgram)>();
        if (subPrograms.Count == 0)
            return picked;

        var seenBlobs = new HashSet<int>();

        void AddIfNew(string tag, ShaderSubProgramRef sp)
        {
            var blobIndex = sp.Element.GetProperty("m_BlobIndex").GetInt32();
            if (seenBlobs.Add(blobIndex))
                picked.Add((tag, sp));
        }

        // 1. Base variant + every custom feature keyword combination (minimal total keywords).
        var byFeature = new Dictionary<string, (string[] Feats, int TotalCount, ShaderSubProgramRef SubProgram)>(
            StringComparer.Ordinal);

        foreach (var sp in subPrograms)
        {
            var kws = ResolveSubProgramKeywords(sp.Element, invNameIndices);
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
                (int Penalty, ShaderSubProgramRef SubProgram)? best = null;
                foreach (var sp in subPrograms)
                {
                    var kws = ResolveSubProgramKeywords(sp.Element, invNameIndices);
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
        foreach (var field in new[] { "m_GlobalKeywordIndices", "m_LocalKeywordIndices", "m_KeywordIndices" })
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
