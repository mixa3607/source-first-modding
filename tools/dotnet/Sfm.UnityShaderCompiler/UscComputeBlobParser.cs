using System.Buffers.Binary;
using System.Text;

namespace Sfm.UnityShaderCompiler;

/// <summary>
/// Parses Unity's serialized <c>ComputeShaderKernel</c> binary header preceding <c>"DXBC"</c>
/// inside USC <c>computeData:</c> blobs across Unity 2017.4–6000.7.
/// </summary>
internal static class UscComputeBlobParser
{
    public static CompiledStageBindings ExtractComputeBindings(ReadOnlySpan<byte> rawBlob)
    {
        var dxbcIdx = rawBlob.IndexOf("DXBC"u8);
        if (dxbcIdx < 4 || dxbcIdx + 28 > rawBlob.Length)
            return new CompiledStageBindings();

        var dxbcLen = BinaryPrimitives.ReadUInt32LittleEndian(rawBlob.Slice(dxbcIdx + 0x18, 4));
        var header = rawBlob[..dxbcIdx];

        if (header.Length >= 40 && BinaryPrimitives.ReadUInt64LittleEndian(header) == ulong.MaxValue)
        {
            var formatVersion = BinaryPrimitives.ReadUInt32LittleEndian(header.Slice(8, 4));
            ReadOnlySpan<(int ResTailBytes, int SamplerTailBytes)> layouts = formatVersion >= 3
                ? [(24, 12), (16, 8), (12, 8)]
                : [(12, 8), (16, 8), (24, 12)];

            foreach (var (resTail, smpTail) in layouts)
            {
                if (TryParseModernComputeHeader(header, preambleLen: 40, resTail, smpTail, dxbcLen, out var parsed))
                    return parsed;
            }
        }
        else
        {
            if (TryParseModernComputeHeader(header, preambleLen: 20, resTailBytes: 12, samplerTailBytes: 8, dxbcLen, out var parsed2020))
                return parsed2020;

            if (TryParseModernComputeHeader(header, preambleLen: 20, resTailBytes: 16, samplerTailBytes: 8, dxbcLen, out var parsed2020Ext))
                return parsed2020Ext;

            if (TryParseLegacy2017ComputeHeader(header, dxbcLen, out var parsed2017))
                return parsed2017;
        }

        return new CompiledStageBindings();
    }

    private static bool TryParseModernComputeHeader(
        ReadOnlySpan<byte> header,
        int preambleLen,
        int resTailBytes,
        int samplerTailBytes,
        uint expectedCodeLen,
        out CompiledStageBindings bindings)
    {
        bindings = new CompiledStageBindings();
        if (header.Length < preambleLen + 16)
            return false;

        var reader = new ComputeBlobReader(header, preambleLen);
        if (!TryReadConstantBufferPool(ref reader, countIs64Bit: true, alignStrings4: false, out var cbPool))
            return false;

        if (!reader.TryReadCount(countIs64Bit: true, out var kernelCount) || kernelCount == 0 || kernelCount > 16)
            return false;

        for (var k = 0; k < kernelCount; k++)
        {
            if (!reader.TryReadString(align4: false, out _)) // kernel name
                return false;

            // 1. Constant buffer bindings
            if (!reader.TryReadCount(countIs64Bit: true, out var cbsCount) || cbsCount > 128)
                return false;
            var cbSlots = new List<(string Name, int Slot)>(cbsCount);
            for (var i = 0; i < cbsCount; i++)
            {
                if (!TryReadModernResource(ref reader, resTailBytes, out var name, out var bindPoint, out _))
                    return false;
                cbSlots.Add((name, bindPoint));
            }

            // 2. Textures
            if (!reader.TryReadCount(countIs64Bit: true, out var texCount) || texCount > 256)
                return false;
            var textures = new List<ShaderTexSlot>(texCount);
            for (var i = 0; i < texCount; i++)
            {
                if (!TryReadModernResource(ref reader, resTailBytes, out var name, out var bindPoint, out var samplerBindPoint))
                    return false;
                textures.Add(new ShaderTexSlot(name, bindPoint, samplerBindPoint));
            }

            // 3. InBuffers (SRV buffers)
            if (!reader.TryReadCount(countIs64Bit: true, out var inBufCount) || inBufCount > 256)
                return false;
            var buffers = new List<ShaderBufferSlot>(inBufCount);
            for (var i = 0; i < inBufCount; i++)
            {
                if (!TryReadModernResource(ref reader, resTailBytes, out var name, out var bindPoint, out _))
                    return false;
                buffers.Add(new ShaderBufferSlot(name, bindPoint));
            }

            // 4. OutBuffers (UAVs)
            if (!reader.TryReadCount(countIs64Bit: true, out var outBufCount) || outBufCount > 256)
                return false;
            var uavs = new List<ShaderUavSlot>(outBufCount);
            for (var i = 0; i < outBufCount; i++)
            {
                if (!TryReadModernResource(ref reader, resTailBytes, out var name, out var bindPoint, out _))
                    return false;
                uavs.Add(new ShaderUavSlot(name, bindPoint));
            }

            // 5. BuiltinSamplers
            if (!reader.TryReadCount(countIs64Bit: true, out var smpCount) || smpCount > 64)
                return false;
            var samplers = new List<ShaderSamplerSlot>(smpCount);
            for (var i = 0; i < smpCount; i++)
            {
                if (!reader.TryReadInt32(out var inlineFlags) || !reader.TryReadInt32(out var bindPoint))
                    return false;
                if (samplerTailBytes > 8 && !reader.TrySkip(samplerTailBytes - 8))
                    return false;
                samplers.Add(new ShaderSamplerSlot(inlineFlags, bindPoint));
            }

            // 6. Code byte length (must match DXBC size and land exactly at DXBC offset)
            if (!reader.TryReadUInt64(out var codeLen) || codeLen != expectedCodeLen)
                return false;

            if (k == 0)
                PopulateComputeBindings(bindings, cbPool, cbSlots, textures, buffers, uavs, samplers);
        }

        return reader.Position == header.Length;
    }

    private static bool TryParseLegacy2017ComputeHeader(
        ReadOnlySpan<byte> header,
        uint expectedCodeLen,
        out CompiledStageBindings bindings)
    {
        bindings = new CompiledStageBindings();
        const int preambleLen = 12;
        if (header.Length < preambleLen + 8)
            return false;

        var reader = new ComputeBlobReader(header, preambleLen);
        if (!TryReadConstantBufferPool(ref reader, countIs64Bit: false, alignStrings4: true, out var cbPool))
            return false;

        if (!reader.TryReadCount(countIs64Bit: false, out var kernelCount) || kernelCount == 0 || kernelCount > 16)
            return false;

        for (var k = 0; k < kernelCount; k++)
        {
            if (!reader.TryReadString(align4: true, out _)) // kernel name
                return false;

            // 1. Constant buffers
            if (!reader.TryReadCount(countIs64Bit: false, out var cbsCount) || cbsCount > 128)
                return false;
            var cbSlots = new List<(string Name, int Slot)>(cbsCount);
            for (var i = 0; i < cbsCount; i++)
            {
                if (!TryReadLegacy2017Resource(ref reader, isTexture: false, out var name, out var bindPoint, out _))
                    return false;
                cbSlots.Add((name, bindPoint));
            }

            // 2. Textures (bindPoint packs low i16 tSlot and high i16 sSlot)
            if (!reader.TryReadCount(countIs64Bit: false, out var texCount) || texCount > 256)
                return false;
            var textures = new List<ShaderTexSlot>(texCount);
            for (var i = 0; i < texCount; i++)
            {
                if (!TryReadLegacy2017Resource(ref reader, isTexture: true, out var name, out var tSlot, out var sSlot))
                    return false;
                textures.Add(new ShaderTexSlot(name, tSlot, sSlot));
            }

            // 3. BuiltinSamplers (in 2017.4, serialized BEFORE inBuffers/outBuffers)
            if (!reader.TryReadCount(countIs64Bit: false, out var smpCount) || smpCount > 64)
                return false;
            var samplers = new List<ShaderSamplerSlot>(smpCount);
            for (var i = 0; i < smpCount; i++)
            {
                if (!reader.TryReadInt32(out var inlineFlags) || !reader.TryReadInt32(out var bindPoint))
                    return false;
                samplers.Add(new ShaderSamplerSlot(inlineFlags, bindPoint));
            }

            // 4. InBuffers
            if (!reader.TryReadCount(countIs64Bit: false, out var inBufCount) || inBufCount > 256)
                return false;
            var buffers = new List<ShaderBufferSlot>(inBufCount);
            for (var i = 0; i < inBufCount; i++)
            {
                if (!TryReadLegacy2017Resource(ref reader, isTexture: false, out var name, out var bindPoint, out _))
                    return false;
                buffers.Add(new ShaderBufferSlot(name, bindPoint));
            }

            // 5. OutBuffers
            if (!reader.TryReadCount(countIs64Bit: false, out var outBufCount) || outBufCount > 256)
                return false;
            var uavs = new List<ShaderUavSlot>(outBufCount);
            for (var i = 0; i < outBufCount; i++)
            {
                if (!TryReadLegacy2017Resource(ref reader, isTexture: false, out var name, out var bindPoint, out _))
                    return false;
                uavs.Add(new ShaderUavSlot(name, bindPoint));
            }

            // 6. Code byte length (u32)
            if (!reader.TryReadUInt32(out var codeLen) || codeLen != expectedCodeLen)
                return false;

            if (k == 0)
                PopulateComputeBindings(bindings, cbPool, cbSlots, textures, buffers, uavs, samplers);
        }

        return reader.Position == header.Length;
    }

    private static bool TryReadConstantBufferPool(
        ref ComputeBlobReader reader,
        bool countIs64Bit,
        bool alignStrings4,
        out List<ShaderCbLayout> pool)
    {
        pool = [];
        if (!reader.TryReadCount(countIs64Bit, out var cbCount) || cbCount > 128)
            return false;

        for (var i = 0; i < cbCount; i++)
        {
            if (!reader.TryReadString(alignStrings4, out var cbName) ||
                !reader.TryReadInt32(out var byteSize) ||
                byteSize < 0 ||
                !reader.TryReadCount(countIs64Bit, out var paramCount) ||
                paramCount > 2048)
            {
                return false;
            }

            var layout = new ShaderCbLayout
            {
                Name = cbName,
                Size = byteSize,
            };

            for (var p = 0; p < paramCount; p++)
            {
                if (!reader.TryReadString(alignStrings4, out var paramName) ||
                    !reader.TryReadInt32(out var dataType) ||
                    !reader.TryReadInt32(out var offset) ||
                    !reader.TryReadInt32(out var arraySize) ||
                    !reader.TryReadInt32(out var rows) ||
                    !reader.TryReadInt32(out var cols))
                {
                    return false;
                }

                if (offset < 0 || arraySize < 0 || rows < 0 || cols < 0 || rows > 16 || cols > 16)
                    return false;

                var effRows = Math.Max(1, rows);
                var effCols = Math.Max(1, cols);
                var isMatrix = effRows > 1 && effCols > 1;
                layout.Vars.Add(new ShaderVarBinding(
                    paramName,
                    offset,
                    isMatrix,
                    effRows,
                    effCols,
                    arraySize,
                    (UscShaderParamType)dataType));
            }

            pool.Add(layout);
        }

        return true;
    }

    private static bool TryReadModernResource(
        ref ComputeBlobReader reader,
        int tailBytes,
        out string name,
        out int bindPoint,
        out int samplerBindPoint)
    {
        name = string.Empty;
        bindPoint = -1;
        samplerBindPoint = -1;

        if (!reader.TryReadString(align4: false, out name) ||
            !reader.TryReadString(align4: false, out _)) // generatedName
        {
            return false;
        }

        if (tailBytes == 24)
        {
            // Unity 6000.7+: [i32 bindPoint][u32 bindSet][i32 samplerBindPoint][u32 samplerBindSet][i32 texDim][u32 flags]
            return reader.TryReadInt32(out bindPoint) &&
                   reader.TrySkip(4) &&
                   reader.TryReadInt32(out samplerBindPoint) &&
                   reader.TrySkip(12);
        }

        // Unity 2020.3–6000.3: [i32 bindPoint][i32 samplerBindPoint][i32 texDim](+ optional [u32 extra] in 6000.3)
        return reader.TryReadInt32(out bindPoint) &&
               reader.TryReadInt32(out samplerBindPoint) &&
               reader.TrySkip(tailBytes - 8);
    }

    private static bool TryReadLegacy2017Resource(
        ref ComputeBlobReader reader,
        bool isTexture,
        out string name,
        out int bindPoint,
        out int samplerBindPoint)
    {
        name = string.Empty;
        bindPoint = -1;
        samplerBindPoint = -1;

        if (!reader.TryReadString(align4: true, out name) ||
            !reader.TryReadString(align4: true, out _) || // generatedName ("<noninit>")
            !reader.TryReadInt32(out var rawBind) ||
            !reader.TrySkip(8)) // secondary + texDim
        {
            return false;
        }

        if (isTexture)
        {
            bindPoint = (short)(rawBind & 0xFFFF);
            samplerBindPoint = (short)((rawBind >> 16) & 0xFFFF);
        }
        else
        {
            bindPoint = rawBind;
            samplerBindPoint = -1;
        }

        return true;
    }

    private static void PopulateComputeBindings(
        CompiledStageBindings bindings,
        List<ShaderCbLayout> cbPool,
        List<(string Name, int Slot)> cbSlots,
        List<ShaderTexSlot> textures,
        List<ShaderBufferSlot> buffers,
        List<ShaderUavSlot> uavs,
        List<ShaderSamplerSlot> samplers)
    {
        foreach (var cb in cbPool)
            bindings.ConstantBuffers[cb.Name] = cb;

        foreach (var (name, slot) in cbSlots)
        {
            if (!bindings.ConstantBuffers.TryGetValue(name, out var cb))
            {
                cb = new ShaderCbLayout { Name = name, Size = 0 };
                bindings.ConstantBuffers[name] = cb;
            }

            cb.Slot = slot;
        }

        bindings.Textures.AddRange(textures);
        bindings.Buffers.AddRange(buffers);
        bindings.Uavs.AddRange(uavs);
        bindings.Samplers.AddRange(samplers);
    }

    private ref struct ComputeBlobReader(ReadOnlySpan<byte> data, int startOffset)
    {
        private readonly ReadOnlySpan<byte> _data = data;

        public int Position { get; private set; } = startOffset;

        public bool TrySkip(int count)
        {
            if (count < 0 || Position + count > _data.Length)
                return false;
            Position += count;
            return true;
        }

        public bool TryReadInt32(out int value)
        {
            if (Position + 4 > _data.Length)
            {
                value = 0;
                return false;
            }

            value = BinaryPrimitives.ReadInt32LittleEndian(_data.Slice(Position, 4));
            Position += 4;
            return true;
        }

        public bool TryReadUInt32(out uint value)
        {
            if (Position + 4 > _data.Length)
            {
                value = 0;
                return false;
            }

            value = BinaryPrimitives.ReadUInt32LittleEndian(_data.Slice(Position, 4));
            Position += 4;
            return true;
        }

        public bool TryReadUInt64(out ulong value)
        {
            if (Position + 8 > _data.Length)
            {
                value = 0;
                return false;
            }

            value = BinaryPrimitives.ReadUInt64LittleEndian(_data.Slice(Position, 8));
            Position += 8;
            return true;
        }

        public bool TryReadCount(bool countIs64Bit, out int count)
        {
            if (countIs64Bit)
            {
                if (!TryReadUInt64(out var raw) || raw > int.MaxValue)
                {
                    count = 0;
                    return false;
                }

                count = (int)raw;
                return true;
            }

            if (!TryReadUInt32(out var raw32) || raw32 > int.MaxValue)
            {
                count = 0;
                return false;
            }

            count = (int)raw32;
            return true;
        }

        public bool TryReadString(bool align4, out string value)
        {
            value = string.Empty;
            if (!TryReadUInt32(out var len) || len > 4096 || Position + (int)len > _data.Length)
                return false;

            var slice = _data.Slice(Position, (int)len);
            for (var i = 0; i < slice.Length; i++)
            {
                var b = slice[i];
                if (b < 0x20 || b > 0x7E)
                    return false;
            }

            value = Encoding.ASCII.GetString(slice);
            Position += (int)len;
            if (align4)
            {
                var pad = (4 - ((int)len & 3)) & 3;
                if (Position + pad > _data.Length)
                    return false;
                Position += pad;
            }

            return true;
        }
    }
}
