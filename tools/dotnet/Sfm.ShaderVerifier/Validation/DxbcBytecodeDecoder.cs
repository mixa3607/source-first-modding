using System.Buffers.Binary;
using Vortice.Direct3D;

namespace Sfm.ShaderVerifier.Validation;

/// <summary>
/// Decodes SM 4.0/5.0 DXBC <c>SHDR</c>/<c>SHEX</c> bytecode tokens directly when Unity strips the
/// <c>RDEF</c> reflection chunk from compiled shaders.
/// </summary>
internal static class DxbcBytecodeDecoder
{
    public static void PopulateFromStrippedBytecode(
        ReadOnlySpan<byte> dxbc,
        Dictionary<int, ReflectedSrvBinding> srvs,
        Dictionary<int, ReflectedUavBinding> uavs,
        Dictionary<int, bool> samplers,
        ref bool hasInterlocked,
        ref uint tx,
        ref uint ty,
        ref uint tz,
        ref InputPrimitive inputPrimitive,
        ref uint controlPoints)
    {
        if (dxbc.Length < 36 || !dxbc[..4].SequenceEqual("DXBC"u8))
            return;

        var chunkCount = BinaryPrimitives.ReadUInt32LittleEndian(dxbc.Slice(28, 4));
        if (chunkCount > 64 || 32 + (chunkCount * 4) > (uint)dxbc.Length)
            return;

        ReadOnlySpan<byte> shdrPayload = default;
        for (uint c = 0; c < chunkCount; c++)
        {
            var chunkOff = (int)BinaryPrimitives.ReadUInt32LittleEndian(dxbc.Slice(32 + ((int)c * 4), 4));
            if (chunkOff < 0 || chunkOff + 8 > dxbc.Length)
                continue;

            var tag = dxbc.Slice(chunkOff, 4);
            if (!tag.SequenceEqual("SHEX"u8) && !tag.SequenceEqual("SHDR"u8))
                continue;

            var chunkSize = (int)BinaryPrimitives.ReadUInt32LittleEndian(dxbc.Slice(chunkOff + 4, 4));
            if (chunkSize >= 8 && chunkOff + 8 + chunkSize <= dxbc.Length)
            {
                shdrPayload = dxbc.Slice(chunkOff + 8, chunkSize);
                break;
            }
        }

        if (shdrPayload.Length < 8)
            return;

        var dwordCount = shdrPayload.Length / 4;
        var tokens = new uint[dwordCount];
        for (var i = 0; i < dwordCount; i++)
            tokens[i] = BinaryPrimitives.ReadUInt32LittleEndian(shdrPayload.Slice(i * 4, 4));

        var allocUavs = new HashSet<int>();
        var consumeUavs = new HashSet<int>();

        var idx = 2;
        while (idx < tokens.Length)
        {
            var op0 = tokens[idx];
            var opcode = op0 & 0x7FFu;

            if (opcode == 53u) // D3D10_SB_OPCODE_CUSTOMDATA
            {
                if (idx + 1 >= tokens.Length)
                    break;
                var customLen = (int)tokens[idx + 1];
                idx += Math.Max(2, customLen);
                continue;
            }

            var instLen = (int)((op0 >> 24) & 0x7Fu);
            if (instLen <= 0 || idx + instLen > tokens.Length)
                break;

            var instEnd = idx + instLen;
            var p = idx + 1;
            if ((op0 & 0x80000000u) != 0)
            {
                while (p < instEnd && (tokens[p] & 0x80000000u) != 0)
                    p++;
                p++;
            }

            switch (opcode)
            {
                case 88u: // D3D10_SB_OPCODE_DCL_RESOURCE
                {
                    if (TryReadDeclaredRegisterSlot(tokens, ref p, instEnd, out var slot) && p < instEnd)
                    {
                        var dim = MapBytecodeDimension((op0 >> 11) & 0x1Fu);
                        var numSamples = (op0 >> 16) & 0x7Fu;
                        var (retType, compCount) = DecodeReturnTypeToken(tokens[p]);
                        srvs[slot] = new ReflectedSrvBinding(
                            slot,
                            string.Empty,
                            ShaderInputType.Texture,
                            dim,
                            retType,
                            numSamples,
                            compCount);
                    }

                    break;
                }

                case 90u: // D3D10_SB_OPCODE_DCL_SAMPLER
                {
                    if (TryReadDeclaredRegisterSlot(tokens, ref p, instEnd, out var slot))
                    {
                        var mode = (op0 >> 11) & 0xFu;
                        samplers[slot] = mode == 1u; // D3D10_SB_SAMPLER_MODE_COMPARISON
                    }

                    break;
                }

                case 93u: // D3D10_SB_OPCODE_DCL_GS_INPUT_PRIMITIVE
                {
                    if (inputPrimitive == InputPrimitive.Undefined)
                        inputPrimitive = MapBytecodeInputPrimitive((op0 >> 11) & 0x3Fu);
                    break;
                }

                case 147u: // D3D11_SB_OPCODE_DCL_INPUT_CONTROL_POINT_COUNT
                {
                    if (controlPoints == 0)
                        controlPoints = (op0 >> 11) & 0x3Fu;
                    break;
                }

                case 155u: // D3D11_SB_OPCODE_DCL_THREAD_GROUP
                {
                    if (tx == 0 && ty == 0 && tz == 0 && p + 3 <= instEnd)
                    {
                        tx = tokens[p];
                        ty = tokens[p + 1];
                        tz = tokens[p + 2];
                    }

                    break;
                }

                case 156u: // D3D11_SB_OPCODE_DCL_UNORDERED_ACCESS_VIEW_TYPED
                {
                    if (TryReadDeclaredRegisterSlot(tokens, ref p, instEnd, out var slot) && p < instEnd)
                    {
                        var dim = MapBytecodeDimension((op0 >> 11) & 0x1Fu);
                        var (retType, compCount) = DecodeReturnTypeToken(tokens[p]);
                        var stride = (uint)(Math.Clamp(compCount, 1, 4) * 4);
                        uavs[slot] = new ReflectedUavBinding(
                            slot,
                            string.Empty,
                            ShaderInputType.UnorderedAccessViewRWTyped,
                            dim,
                            retType,
                            stride,
                            compCount,
                            HasCounter: false,
                            IsAppendOrConsume: false);
                    }

                    break;
                }

                case 157u: // D3D11_SB_OPCODE_DCL_UNORDERED_ACCESS_VIEW_RAW
                {
                    if (TryReadDeclaredRegisterSlot(tokens, ref p, instEnd, out var slot))
                    {
                        uavs[slot] = new ReflectedUavBinding(
                            slot,
                            string.Empty,
                            ShaderInputType.UnorderedAccessViewRWByteAddress,
                            ShaderResourceViewDimension.BufferExtended,
                            ResourceReturnType.Mixed,
                            Stride: 4u,
                            ComponentCount: 1,
                            HasCounter: false,
                            IsAppendOrConsume: false);
                    }

                    break;
                }

                case 158u: // D3D11_SB_OPCODE_DCL_UNORDERED_ACCESS_VIEW_STRUCTURED
                {
                    if (TryReadDeclaredRegisterSlot(tokens, ref p, instEnd, out var slot) && p < instEnd)
                    {
                        var stride = Math.Max(4u, tokens[p]);
                        uavs[slot] = new ReflectedUavBinding(
                            slot,
                            string.Empty,
                            ShaderInputType.UnorderedAccessViewRWStructured,
                            ShaderResourceViewDimension.Buffer,
                            ResourceReturnType.Mixed,
                            stride,
                            ComponentCount: 1,
                            HasCounter: false,
                            IsAppendOrConsume: false);
                    }

                    break;
                }

                case 161u: // D3D11_SB_OPCODE_DCL_RESOURCE_RAW
                {
                    if (TryReadDeclaredRegisterSlot(tokens, ref p, instEnd, out var slot))
                    {
                        srvs[slot] = new ReflectedSrvBinding(
                            slot,
                            string.Empty,
                            ShaderInputType.ByteAddress,
                            ShaderResourceViewDimension.BufferExtended,
                            ResourceReturnType.Mixed,
                            NumSamplesOrStride: 4u,
                            ComponentCount: 1);
                    }

                    break;
                }

                case 162u: // D3D11_SB_OPCODE_DCL_RESOURCE_STRUCTURED
                {
                    if (TryReadDeclaredRegisterSlot(tokens, ref p, instEnd, out var slot) && p < instEnd)
                    {
                        var stride = Math.Max(4u, tokens[p]);
                        srvs[slot] = new ReflectedSrvBinding(
                            slot,
                            string.Empty,
                            ShaderInputType.Structured,
                            ShaderResourceViewDimension.Buffer,
                            ResourceReturnType.Mixed,
                            stride,
                            ComponentCount: 1);
                    }

                    break;
                }

                case >= 169u and <= 189u: // D3D11_SB_OPCODE_ATOMIC_* and IMM_ATOMIC_*
                {
                    if (opcode is 178u or 179u) // IMM_ATOMIC_ALLOC / IMM_ATOMIC_CONSUME (Append/Consume counter, not integer atomic)
                    {
                        for (var t = p; t + 1 < instEnd; t++)
                        {
                            // D3D11_SB_OPERAND_TYPE_UNORDERED_ACCESS_VIEW == 30 (0x1E) in bits [19:12]
                            if (((tokens[t] >> 12) & 0xFFu) == 30u)
                            {
                                var opPos = t;
                                if (TryReadDeclaredRegisterSlot(tokens, ref opPos, instEnd, out var uavSlot))
                                {
                                    if (opcode == 178u)
                                        allocUavs.Add(uavSlot);
                                    else
                                        consumeUavs.Add(uavSlot);
                                    break;
                                }
                            }
                        }
                    }
                    else
                    {
                        hasInterlocked = true;
                    }

                    break;
                }
            }

            idx = instEnd;
        }

        foreach (var slot in allocUavs.Union(consumeUavs))
        {
            if (!uavs.TryGetValue(slot, out var existing) ||
                existing.InputType != ShaderInputType.UnorderedAccessViewRWStructured)
            {
                continue;
            }

            var hasAlloc = allocUavs.Contains(slot);
            var hasConsume = consumeUavs.Contains(slot);
            var upgradedType = (hasAlloc, hasConsume) switch
            {
                (true, false) => ShaderInputType.UnorderedAccessViewAppendStructured,
                (false, true) => ShaderInputType.UnorderedAccessViewConsumeStructured,
                _ => ShaderInputType.UnorderedAccessViewRWStructuredWithCounter,
            };
            uavs[slot] = existing with
            {
                InputType = upgradedType,
                HasCounter = true,
                IsAppendOrConsume = upgradedType is ShaderInputType.UnorderedAccessViewAppendStructured
                    or ShaderInputType.UnorderedAccessViewConsumeStructured,
            };
        }
    }

    private static bool TryReadDeclaredRegisterSlot(uint[] tokens, ref int p, int instEnd, out int slot)
    {
        slot = -1;
        if (p >= instEnd)
            return false;

        var opTok = tokens[p++];
        if ((opTok & 0x80000000u) != 0)
        {
            if (p >= instEnd)
                return false;
            p++; // extended operand token
        }

        var indexDim = (opTok >> 20) & 0x3u;
        if (indexDim == 1u)
        {
            if (p >= instEnd)
                return false;
            slot = (int)tokens[p++];
            return true;
        }

        if (indexDim == 3u)
        {
            // SM 5.1 bounded register declaration: [id, lowerBound, upperBound]
            if (p + 3 > instEnd)
                return false;
            slot = (int)tokens[p + 1];
            p += 3;
            return true;
        }

        return false;
    }

    private static InputPrimitive MapBytecodeInputPrimitive(uint prim) =>
        prim switch
        {
            1u => InputPrimitive.Point,
            2u => InputPrimitive.Line,
            3u => InputPrimitive.Triangle,
            6u => InputPrimitive.LineAdjacency,
            7u => InputPrimitive.TriangleAdjacency,
            >= 8u and <= 39u => (InputPrimitive)prim,
            _ => InputPrimitive.Undefined,
        };

    private static ShaderResourceViewDimension MapBytecodeDimension(uint dim) =>
        dim switch
        {
            1u => ShaderResourceViewDimension.Buffer,
            2u => ShaderResourceViewDimension.Texture1D,
            3u => ShaderResourceViewDimension.Texture2D,
            4u => ShaderResourceViewDimension.Texture2DMultisampled,
            5u => ShaderResourceViewDimension.Texture3D,
            6u => ShaderResourceViewDimension.TextureCube,
            7u => ShaderResourceViewDimension.Texture1DArray,
            8u => ShaderResourceViewDimension.Texture2DArray,
            9u => ShaderResourceViewDimension.Texture2DMultisampledArray,
            10u => ShaderResourceViewDimension.TextureCubeArray,
            _ => ShaderResourceViewDimension.Texture2D,
        };

    private static (ResourceReturnType ReturnType, int ComponentCount) DecodeReturnTypeToken(uint rt)
    {
        var first = rt & 0xFu;
        var compCount = 0;
        for (var i = 0; i < 4; i++)
        {
            if (((rt >> (i * 4)) & 0xFu) != 0)
                compCount++;
        }

        var retType = first switch
        {
            1u => ResourceReturnType.UNorm,
            2u => ResourceReturnType.SNorm,
            3u => ResourceReturnType.SInt,
            4u => ResourceReturnType.UInt,
            5u => ResourceReturnType.Float,
            6u => ResourceReturnType.Mixed,
            7u => ResourceReturnType.Double,
            _ => ResourceReturnType.Float,
        };

        return (retType, Math.Clamp(compCount, 1, 4));
    }
}
