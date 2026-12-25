using System.Buffers.Binary;
using System.Text;
using System.Text.Json;
using K4os.Compression.LZ4;

namespace Sfm.Tools.Services.Unity.Shaders;

internal readonly record struct ShaderSubProgramRef(JsonElement Element, int? ParameterBlobIndex);

internal static class UnityShaderBlobParser
{
    private const uint Unity2021SubProgramVersion = 202012090;
    private const int D3D11PlatformId = 4;

    private readonly record struct RawCbParam(
        string Name,
        int Type,
        int Rows,
        int Cols,
        bool IsMatrix,
        int ArraySize,
        int Offset);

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
        if (segments.Length == 0)
            throw new InvalidDataException("Shader platform blob contains no segments.");
        var tableOffset = 4 + blobIndex * 12;
        var table = segments[0].AsSpan();
        if (blobIndex < 0 || tableOffset + 12 > table.Length)
            throw new InvalidDataException($"Shader blobIndex {blobIndex} is out of bounds (table size={table.Length}).");

        var off = (int)BinaryPrimitives.ReadUInt32LittleEndian(table.Slice(tableOffset, 4));
        var length = (int)BinaryPrimitives.ReadUInt32LittleEndian(table.Slice(tableOffset + 4, 4));
        var segIdx = (int)BinaryPrimitives.ReadUInt32LittleEndian(table.Slice(tableOffset + 8, 4));
        if (segIdx >= 0 && segIdx < segments.Length && off >= 0 && length >= 0 && off + length <= segments[segIdx].Length)
            return segments[segIdx].AsSpan(off, length);

        throw new InvalidDataException(
            $"Shader blob entry {blobIndex} (seg={segIdx}, off={off}, len={length}) exceeds decompressed segment bounds.");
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
        _ = reader.ReadU32(); // programType
        _ = reader.ReadU32(); // statsAlu
        _ = reader.ReadU32(); // statsTex
        _ = reader.ReadU32(); // statsFlow
        _ = reader.ReadU32(); // tierOrFlags

        if (version >= Unity2021SubProgramVersion)
        {
            var keywords = ReadAlignedStringList(ref reader);

            var code2021 = reader.ReadAlignedBytes();
            var dxbc2021 = ExtractDxbcBytes(code2021);
            var parameters2021 = new ShaderSubProgramParams();

            ParseChannelsTail(chunk, reader.Position, parameters2021);
            if (commonParameters is { ValueKind: JsonValueKind.Object } common && invNameIndices is not null)
                MergeCommonParameters(common, invNameIndices, parameters2021);
            if (!paramBlob.IsEmpty)
                MergeParameterBlob2021(paramBlob, parameters2021);

            return new ShaderSubProgramEntry(keywords, [], dxbc2021, parameters2021);
        }

        var globalKeywords = ReadAlignedStringList(ref reader);
        var localKeywords = ReadAlignedStringList(ref reader);

        var code = reader.ReadAlignedBytes();
        var dxbc = ExtractDxbcBytes(code);
        var parameters = ParseParamsTail(chunk, reader.Position);

        return new ShaderSubProgramEntry(globalKeywords, localKeywords, dxbc, parameters);
    }

    private static List<string> ReadAlignedStringList(ref BlobReader reader)
    {
        var count = (int)reader.ReadU32();
        var items = new List<string>(count);
        for (var i = 0; i < count; i++)
            items.Add(reader.ReadAlignedString());
        return items;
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

    private static RawCbParam ReadCbParam(ref BlobReader reader)
    {
        var name = reader.ReadAlignedString();
        var type = reader.ReadI32();
        var rows = reader.ReadI32();
        var cols = reader.ReadI32();
        var isMatrix = reader.ReadI32() != 0;
        var arraySize = reader.ReadI32();
        return new RawCbParam(name, type, rows, cols, isMatrix, arraySize, reader.ReadI32());
    }

    private static void AddCbParam(
        RawCbParam param, List<ShaderBufferField> fields, List<ShaderMatrixField> matrices,
        bool forceMatrix = false, bool forceField = false)
    {
        if (forceMatrix || (!forceField && (param.IsMatrix || param.Rows > 1)))
            matrices.Add(new ShaderMatrixField(param.Name, param.Offset, (param.Offset / 16).ToString(), param.Rows, param.Cols, param.ArraySize, param.Type));
        else
            fields.Add(new ShaderBufferField(param.Name, param.Offset, (param.Offset / 16).ToString(), (param.Offset % 16) / 4, param.Rows, param.Cols, param.ArraySize, param.Type));
    }

    private static void ReadBindingTable(ref BlobReader reader, ShaderSubProgramParams result, bool deduplicate)
    {
        if (reader.Remaining < 4)
            return;

        var bindCount = (int)reader.ReadU32();
        for (var i = 0; i < bindCount; i++)
        {
            var bname = reader.ReadAlignedString();
            var bkind = reader.ReadI32();
            switch (bkind)
            {
                case 0:
                {
                    var tex = new ShaderTextureBinding(bname, reader.ReadI32(), reader.ReadI32(), reader.ReadI32());
                    if (deduplicate) AddUniqueTexture(result, tex);
                    else result.Textures.Add(tex);
                    break;
                }
                case 1:
                {
                    var cb = new ShaderCbBinding(bname, reader.ReadI32());
                    _ = reader.ReadI32();
                    if (deduplicate) AddUniqueCbBinding(result, cb);
                    else result.CbBindings.Add(cb);
                    break;
                }
                case 2:
                {
                    var buf = new ShaderSlotBinding(bname, reader.ReadI32());
                    _ = reader.ReadI32();
                    if (deduplicate) AddUniqueSlotBinding(result.Buffers, buf);
                    else result.Buffers.Add(buf);
                    break;
                }
                case 3:
                {
                    var uav = new ShaderSlotBinding(bname, reader.ReadI32());
                    _ = reader.ReadI32();
                    if (deduplicate) AddUniqueSlotBinding(result.Uavs, uav);
                    else result.Uavs.Add(uav);
                    break;
                }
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

    private static void MergeParameterBlob2021(ReadOnlySpan<byte> paramBlob, ShaderSubProgramParams result)
    {
        var reader = new BlobReader(paramBlob);
        try
        {
            var version = reader.ReadU32();
            if (version == 0)
                result.ParseNote ??= "Parameter blob header version=0";

            var cbCount = (int)reader.ReadU32();
            for (var i = 0; i < cbCount; i++)
            {
                var name = reader.ReadAlignedString();
                var size = reader.ReadI32();

                var fieldCount = (int)reader.ReadU32();
                var fields = new List<ShaderBufferField>(fieldCount);
                var matrices = new List<ShaderMatrixField>();
                for (var f = 0; f < fieldCount; f++)
                    AddCbParam(ReadCbParam(ref reader), fields, matrices);

                var structCount = (int)reader.ReadU32();
                for (var s = 0; s < structCount; s++)
                {
                    var structName = reader.ReadAlignedString();
                    var structOffset = reader.ReadI32();
                    var structArraySize = reader.ReadI32();
                    var structSize = reader.ReadI32();
                    var memberCount = (int)reader.ReadU32();
                    var members = new List<RawCbParam>(memberCount);
                    for (var m = 0; m < memberCount; m++)
                        members.Add(ReadCbParam(ref reader));
                    var count = structArraySize > 1 && structSize > 0 ? Math.Min(structArraySize, 256) : 1;
                    for (var elem = 0; elem < count; elem++)
                    {
                        var prefix = count > 1 ? $"{structName}[{elem}]" : structName;
                        var elemBase = structOffset + (elem * structSize);
                        foreach (var mem in members)
                            AddCbParam(mem with { Name = $"{prefix}.{mem.Name}", Offset = elemBase + mem.Offset }, fields, matrices);
                    }
                }

                if (!string.IsNullOrEmpty(name) || fields.Count > 0 || matrices.Count > 0)
                    MergeConstantBuffer(result, name, size, fields, matrices);
            }

            ReadBindingTable(ref reader, result, deduplicate: true);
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

                void ReadJsonMembers(JsonElement owner, string vecProp, string matProp, int baseOff, string? prefix)
                {
                    if (owner.TryGetProperty(vecProp, out var vecs) && vecs.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var v in vecs.EnumerateArray())
                        {
                            var off = baseOff + (v.TryGetProperty("m_OffsetInConstantBuffer", out var o) ? o.GetInt32() : 0);
                            var dim = v.TryGetProperty("m_Dim", out var d) ? d.GetInt32() : 4;
                            var arr = v.TryGetProperty("m_ArraySize", out var a) ? a.GetInt32() : 0;
                            var type = v.TryGetProperty("m_Type", out var t) ? t.GetInt32() : 0;
                            var fn = prefix is null ? ResolveName(v) : $"{prefix}.{ResolveName(v)}";
                            fields.Add(new ShaderBufferField(fn, off, (off / 16).ToString(), (off % 16) / 4, 1, dim, arr, type));
                        }
                    }

                    if (owner.TryGetProperty(matProp, out var mats) && mats.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var m in mats.EnumerateArray())
                        {
                            var off = baseOff + (m.TryGetProperty("m_OffsetInConstantBuffer", out var o) ? o.GetInt32() : 0);
                            var rows = m.TryGetProperty("m_RowCount", out var r) ? r.GetInt32() : 4;
                            var arr = m.TryGetProperty("m_ArraySize", out var a) ? a.GetInt32() : 0;
                            var type = m.TryGetProperty("m_Type", out var t) ? t.GetInt32() : 0;
                            var mn = prefix is null ? ResolveName(m) : $"{prefix}.{ResolveName(m)}";
                            matrices.Add(new ShaderMatrixField(mn, off, (off / 16).ToString(), rows, 4, arr, type));
                        }
                    }
                }

                ReadJsonMembers(cb, "m_VectorParams", "m_MatrixParams", 0, null);
                if (cb.TryGetProperty("m_StructParams", out var structs) && structs.ValueKind == JsonValueKind.Array)
                {
                    foreach (var st in structs.EnumerateArray())
                    {
                        var stName = ResolveName(st);
                        var stOff = st.TryGetProperty("m_Index", out var idx) ? idx.GetInt32()
                            : st.TryGetProperty("m_OffsetInConstantBuffer", out var o) ? o.GetInt32() : 0;
                        var stArr = st.TryGetProperty("m_ArraySize", out var a) ? a.GetInt32() : 0;
                        var stSize = st.TryGetProperty("m_StructSize", out var sz) ? sz.GetInt32() : 0;
                        var count = stArr > 1 && stSize > 0 ? Math.Min(stArr, 256) : 1;
                        for (var elem = 0; elem < count; elem++)
                            ReadJsonMembers(st, "m_VectorMembers", "m_MatrixMembers", stOff + (elem * stSize), count > 1 ? $"{stName}[{elem}]" : stName);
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
                    AddCbParam(ReadCbParam(ref reader), fields, [], forceField: true);

                var matrixCount = (int)reader.ReadU32();
                var matrices = new List<ShaderMatrixField>(matrixCount);
                for (var m = 0; m < matrixCount; m++)
                    AddCbParam(ReadCbParam(ref reader), [], matrices, forceMatrix: true);

                if (!string.IsNullOrEmpty(name) || fields.Count > 0 || matrices.Count > 0)
                    result.ConstantBuffers.Add(new ShaderConstantBuffer(name, size, fields, matrices));
            }

            ReadBindingTable(ref reader, result, deduplicate: false);
        }
        catch (Exception ex)
        {
            result.ParseError = $"{ex.GetType().Name}: {ex.Message} (at pos={reader.Position}/{chunk.Length})";
        }

        return result;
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
}
