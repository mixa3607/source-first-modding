using AssetRipper.SourceGenerated.Classes.ClassID_48;
using AssetRipper.SourceGenerated.Extensions;
using AssetRipper.SourceGenerated.Extensions.Enums.Shader;
using AssetRipper.SourceGenerated.Subclasses.BufferBindingParameter;
using AssetRipper.SourceGenerated.Subclasses.ConstantBuffer;
using AssetRipper.SourceGenerated.Subclasses.MatrixParameter;
using AssetRipper.SourceGenerated.Subclasses.SerializedPass;
using AssetRipper.SourceGenerated.Subclasses.SerializedPlayerSubProgram;
using AssetRipper.SourceGenerated.Subclasses.SerializedProgram;
using AssetRipper.SourceGenerated.Subclasses.SerializedProgramParameters;
using AssetRipper.SourceGenerated.Subclasses.SerializedShaderFloatValue;
using AssetRipper.SourceGenerated.Subclasses.SerializedShaderRTBlendState;
using AssetRipper.SourceGenerated.Subclasses.SerializedShaderState;
using AssetRipper.SourceGenerated.Subclasses.SerializedStencilOp;
using AssetRipper.SourceGenerated.Subclasses.SerializedSubProgram;
using AssetRipper.SourceGenerated.Subclasses.SerializedTagMap;
using AssetRipper.SourceGenerated.Subclasses.TextureParameter;
using AssetRipper.SourceGenerated.Subclasses.VectorParameter;
using ShaderRipper;

namespace Sfm.AssetRipper.Pipeline.Modifiers.Shaders;

/// <summary>
/// Maps an AssetRipper <see cref="IShader"/> directly to <see cref="ShaderModel"/>
/// using only AssetRipper's source-generated shader AST and compressed platform blobs.
/// </summary>
internal static class ShaderModelBridge
{
    public static ShaderModel? TryBuild(IShader shader)
    {
        if (!shader.Has_ParsedForm())
            return null;

        var form = shader.ParsedForm;
        var name = !string.IsNullOrEmpty(form.Name_R.String)
            ? form.Name_R.String
            : shader.Name_R.String;
        if (string.IsNullOrEmpty(name))
            return null;

        var model = new ShaderModel
        {
            Name = name,
            Fallback = form.FallbackName.String,
            CustomEditor = form.CustomEditorName.String,
        };

        if (form.Has_KeywordNames())
        {
            foreach (var keyword in form.KeywordNames)
                model.KeywordNames.Add(keyword.String);
        }

        if (form.Has_KeywordFlags())
        {
            foreach (var flag in form.KeywordFlags)
                model.KeywordFlags.Add(flag);
        }

        foreach (var prop in form.PropInfo.Props)
        {
            if (string.IsNullOrEmpty(prop.Name.String))
                continue;

            model.Properties.Add(new ShaderProperty
            {
                Name = prop.Name.String,
                Description = prop.Description.String,
                Flags = (int)prop.Flags,
                Type = prop.Type,
                DefaultValue = [prop.DefValue_0_, prop.DefValue_1_, prop.DefValue_2_, prop.DefValue_3_],
                DefaultTexture = prop.DefTexture.DefaultName.String,
                DefaultTextureDim = prop.DefTexture.TexDim,
            });
        }

        ReadPayloads(shader, model);
        ReadStructure(shader, model);
        MergeGlobalsReflection(model);

        return model.Payloads.Count > 0 || model.SubShaders.Count > 0 ? model : null;
    }

    private static void ReadPayloads(IShader shader, ShaderModel model)
    {
        if (!shader.Has_CompressedBlob() || shader.CompressedBlob.Length == 0 || !shader.Has_Platforms())
            return;

        var nested = shader.Has_CompressedLengths_AssetList_AssetList_UInt32();
        var blob = shader.CompressedBlob;

        for (var i = 0; i < shader.Platforms.Count; i++)
        {
            var offsets = ReadPlatformTable(shader, i, nested, TableKind.Offsets);
            var compressedLengths = ReadPlatformTable(shader, i, nested, TableKind.CompressedLengths);
            var decompressedLengths = ReadPlatformTable(shader, i, nested, TableKind.DecompressedLengths);
            if (offsets.Length == 0 || compressedLengths.Length == 0 || decompressedLengths.Length == 0)
                continue;

            model.Payloads.Add(new ShaderPayload
            {
                Platform = (int)shader.Platforms[i],
                Blob = blob,
                Offsets = offsets,
                CompressedLengths = compressedLengths,
                DecompressedLengths = decompressedLengths,
            });
        }
    }

    private enum TableKind
    {
        Offsets,
        CompressedLengths,
        DecompressedLengths,
    }

    private static uint[] ReadPlatformTable(IShader shader, int platformIndex, bool nested, TableKind kind)
    {
        if (nested)
        {
            var table = kind switch
            {
                TableKind.Offsets => shader.Offsets_AssetList_AssetList_UInt32,
                TableKind.CompressedLengths => shader.CompressedLengths_AssetList_AssetList_UInt32,
                _ => shader.DecompressedLengths_AssetList_AssetList_UInt32,
            };
            return table is not null && platformIndex >= 0 && platformIndex < table.Count
                ? [.. table[platformIndex]]
                : [];
        }

        var flat = kind switch
        {
            TableKind.Offsets => shader.Has_Offsets_AssetList_UInt32() ? shader.Offsets_AssetList_UInt32 : null,
            TableKind.CompressedLengths => shader.Has_CompressedLengths_AssetList_UInt32() ? shader.CompressedLengths_AssetList_UInt32 : null,
            _ => shader.Has_DecompressedLengths_AssetList_UInt32() ? shader.DecompressedLengths_AssetList_UInt32 : null,
        };
        if (flat is null || platformIndex >= flat.Count)
            return [];

        return [flat[platformIndex]];
    }

    private static void ReadStructure(IShader shader, ShaderModel model)
    {
        if (!shader.Has_ParsedForm())
            return;

        foreach (var subShader in shader.ParsedForm.SubShaders)
        {
            var sub = new ShaderSubShader { LOD = subShader.LOD };
            ReadTags(subShader.Tags, sub.Tags);

            foreach (var serializedPass in subShader.Passes)
            {
                var pass = new ShaderPass
                {
                    Name = serializedPass.Name_R.String,
                    Kind = (ShaderPassKind)serializedPass.Type,
                    GrabTextureName = serializedPass.TextureName.String,
                    UsePassName = serializedPass.UseName.String,
                };
                ReadTags(serializedPass.Tags, pass.Tags);
                var nameByIndex = ReadNameIndices(serializedPass, pass);
                ReadState(serializedPass.State, pass);
                ReadSubPrograms(serializedPass, pass, nameByIndex);
                sub.Passes.Add(pass);
            }

            model.SubShaders.Add(sub);
        }
    }

    private static Dictionary<int, string> ReadNameIndices(ISerializedPass pass, ShaderPass into)
    {
        var map = new Dictionary<int, string>(pass.NameIndices.Count);
        for (var i = 0; i < pass.NameIndices.Count; i++)
        {
            var entry = pass.NameIndices.GetPair(i);
            var name = entry.Key.String;
            if (string.IsNullOrEmpty(name))
                continue;

            into.NameIndices.Add(name);
            map[entry.Value] = name;
        }

        return map;
    }

    private static void ReadState(ISerializedShaderState state, ShaderPass into)
    {
        if (string.IsNullOrEmpty(into.Name) && !string.IsNullOrEmpty(state.Name_R.String))
            into.Name = state.Name_R.String;
        if (into.Tags.Count == 0)
            ReadTags(state.Tags, into.Tags);

        if (state.Has_ZClip())
            (into.ZClip, into.ZClipName) = ReadFloatState(state.ZClip);
        (into.ZTest, into.ZTestName) = ReadFloatState(state.ZTest);
        (into.ZWrite, into.ZWriteName) = ReadFloatState(state.ZWrite);
        (into.Culling, into.CullingName) = ReadFloatState(state.Culling);
        (into.OffsetFactor, into.OffsetFactorName) = ReadFloatState(state.OffsetFactor);
        (into.OffsetUnits, into.OffsetUnitsName) = ReadFloatState(state.OffsetUnits);
        (into.AlphaToMask, into.AlphaToMaskName) = ReadFloatState(state.AlphaToMask);
        (into.StencilRef, into.StencilRefName) = ReadFloatState(state.StencilRef);
        (into.StencilReadMask, into.StencilReadMaskName) = ReadFloatState(state.StencilReadMask);
        (into.StencilWriteMask, into.StencilWriteMaskName) = ReadFloatState(state.StencilWriteMask);

        into.FogMode = state.FogMode;
        into.FogDensity = state.FogDensity.Value;
        into.FogStart = state.FogStart.Value;
        into.FogEnd = state.FogEnd.Value;
        into.Lighting = state.Lighting;
        into.RtSeparateBlend = state.RtSeparateBlend;

        ISerializedShaderRTBlendState[] rtBlends =
        [
            state.RtBlend0, state.RtBlend1, state.RtBlend2, state.RtBlend3,
            state.RtBlend4, state.RtBlend5, state.RtBlend6, state.RtBlend7,
        ];
        foreach (var rt in rtBlends)
        {
            var blend = new ShaderBlendState();
            (blend.SrcBlend, blend.SrcBlendName) = ReadFloatState(rt.SourceBlend);
            (blend.DestBlend, blend.DestBlendName) = ReadFloatState(rt.DestinationBlend);
            (blend.SrcBlendAlpha, blend.SrcBlendAlphaName) = ReadFloatState(rt.SourceBlendAlpha);
            (blend.DestBlendAlpha, blend.DestBlendAlphaName) = ReadFloatState(rt.DestinationBlendAlpha);
            (blend.BlendOp, blend.BlendOpName) = ReadFloatState(rt.BlendOp);
            (blend.BlendOpAlpha, blend.BlendOpAlphaName) = ReadFloatState(rt.BlendOpAlpha);
            (blend.ColMask, blend.ColMaskName) = ReadFloatState(rt.ColMask);
            into.Blends.Add(blend);
        }

        into.StencilOps.Add(ReadStencilOp(state.StencilOp));
        into.StencilOps.Add(ReadStencilOp(state.StencilOpFront));
        into.StencilOps.Add(ReadStencilOp(state.StencilOpBack));
    }

    private static (float Value, string Name) ReadFloatState(ISerializedShaderFloatValue floatValue) =>
        (floatValue.Value, floatValue.HasName ? floatValue.Name.String : string.Empty);

    private static ShaderStencilOp ReadStencilOp(ISerializedStencilOp source)
    {
        var op = new ShaderStencilOp();
        (op.Comp, op.CompName) = ReadFloatState(source.Comp);
        (op.PassOp, op.PassName) = ReadFloatState(source.Pass);
        (op.Fail, op.FailName) = ReadFloatState(source.Fail);
        (op.ZFail, op.ZFailName) = ReadFloatState(source.ZFail);
        return op;
    }

    private static void ReadTags(SerializedTagMap map, List<(string k, string v)> into)
    {
        for (var i = 0; i < map.Tags.Count; i++)
        {
            var kvp = map.Tags.GetPair(i);
            var key = kvp.Key.String;
            if (!string.IsNullOrEmpty(key))
                into.Add((key, kvp.Value.String));
        }
    }

    private static void ReadSubPrograms(
        ISerializedPass pass,
        ShaderPass into,
        IReadOnlyDictionary<int, string> nameByIndex)
    {
        foreach (var (program, shaderType) in pass.GetProgramsWithType())
        {
            var stageName = shaderType switch
            {
                ShaderType.Vertex => "Vertex",
                ShaderType.Fragment => "Fragment",
                ShaderType.Geometry => "Geometry",
                ShaderType.Hull => "Hull",
                ShaderType.Domain => "Domain",
                _ => string.Empty,
            };
            var commonParams = program.Has_CommonParameters() ? program.CommonParameters : null;

            var hasPlayerVariants = false;
            foreach (var (variant, parameterIndex) in EnumeratePlayerVariants(program))
            {
                hasPlayerVariants = true;
                var info = new ShaderSubProgramInfo
                {
                    Stage = stageName,
                    BlobIndex = (int)variant.BlobIndex,
                    GpuProgramType = variant.GpuProgramType,
                    ParameterBlobIndex = parameterIndex,
                };
                foreach (var kw in variant.KeywordIndices)
                    info.KeywordIndices.Add(kw);
                if (commonParams is not null)
                    ApplyProgramParameters(info, commonParams, nameByIndex);
                into.SubPrograms.Add(info);
            }

            if (hasPlayerVariants)
                continue;

            foreach (var sp in program.SubPrograms)
            {
                var info = new ShaderSubProgramInfo
                {
                    Stage = stageName,
                    BlobIndex = (int)sp.BlobIndex,
                    GpuProgramType = sp.GpuProgramType,
                    ParameterBlobIndex = -1,
                };

                ReadLegacyKeywords(sp, info, nameByIndex);
                ReadLegacyParameters(sp, info, nameByIndex);
                if (commonParams is not null)
                    ApplyProgramParameters(info, commonParams, nameByIndex);
                into.SubPrograms.Add(info);
            }
        }
    }

    private static IEnumerable<(ISerializedPlayerSubProgram Variant, int ParameterIndex)> EnumeratePlayerVariants(
        ISerializedProgram program)
    {
        if (!program.Has_PlayerSubPrograms())
            yield break;

        for (var group = 0; group < program.PlayerSubPrograms.Count; group++)
        {
            var variants = program.PlayerSubPrograms[group];
            var indices = program.Has_ParameterBlobIndices() && group < program.ParameterBlobIndices.Count
                ? program.ParameterBlobIndices[group]
                : null;
            for (var i = 0; i < variants.Count; i++)
            {
                var paramIndex = indices is not null && i < indices.Count ? unchecked((int)indices[i]) : -1;
                yield return (variants[i], paramIndex);
            }
        }
    }

    private static void ReadLegacyKeywords(
        ISerializedSubProgram sp,
        ShaderSubProgramInfo info,
        IReadOnlyDictionary<int, string> nameByIndex)
    {
        if (sp.Has_KeywordIndices())
        {
            foreach (var kw in sp.KeywordIndices)
                info.KeywordIndices.Add(kw);
            return;
        }

        if (sp.Has_GlobalKeywordIndices())
            AddPassKeywords(info, sp.GlobalKeywordIndices, nameByIndex);

        if (sp.Has_LocalKeywordIndices())
            AddPassKeywords(info, sp.LocalKeywordIndices, nameByIndex);
    }

    private static void AddPassKeywords(
        ShaderSubProgramInfo info,
        IEnumerable<ushort> indices,
        IReadOnlyDictionary<int, string> nameByIndex)
    {
        info.PassKeywords ??= [];
        foreach (var index in indices)
        {
            if (nameByIndex.TryGetValue(index, out var keyword)
                && !string.IsNullOrEmpty(keyword)
                && !info.PassKeywords.Contains(keyword))
            {
                info.PassKeywords.Add(keyword);
            }
        }
    }

    private static void ReadLegacyParameters(
        ISerializedSubProgram sp,
        ShaderSubProgramInfo info,
        IReadOnlyDictionary<int, string> nameByIndex)
    {
        if (sp.Has_Parameters())
        {
            ApplyProgramParameters(info, sp.Parameters, nameByIndex);
            return;
        }

        if (sp.Has_ConstantBufferBindings())
            AddConstantBufferBindings(info, sp.ConstantBufferBindings, nameByIndex);

        if (sp.Has_ConstantBuffers())
            AddConstantBuffers(info, sp.ConstantBuffers, nameByIndex);

        if (sp.Has_VectorParams() || sp.Has_MatrixParams())
        {
            var directGlobals = BuildGlobalsFromTopLevel(
                sp.Has_VectorParams() ? sp.VectorParams : [],
                sp.Has_MatrixParams() ? sp.MatrixParams : [],
                nameByIndex);
            if (directGlobals is not null)
                MergeGlobals(info, directGlobals);
        }

        if (sp.Has_TextureParams())
            AddTextures(info, sp.TextureParams, nameByIndex);
    }

    private static void ApplyProgramParameters(
        ShaderSubProgramInfo info,
        ISerializedProgramParameters parameters,
        IReadOnlyDictionary<int, string> nameByIndex)
    {
        AddConstantBufferBindings(info, parameters.ConstantBufferBindings, nameByIndex);
        AddConstantBuffers(info, parameters.ConstantBuffers, nameByIndex);

        if (parameters.Has_VectorParams() || parameters.Has_MatrixParams())
        {
            var topLevel = BuildGlobalsFromTopLevel(
                parameters.Has_VectorParams() ? parameters.VectorParams : [],
                parameters.Has_MatrixParams() ? parameters.MatrixParams : [],
                nameByIndex);
            if (topLevel is not null)
                MergeGlobals(info, topLevel);
        }

        AddTextures(info, parameters.TextureParams, nameByIndex);
    }

    private static void AddConstantBufferBindings(
        ShaderSubProgramInfo info,
        IEnumerable<IBufferBindingParameter> bindings,
        IReadOnlyDictionary<int, string> nameByIndex)
    {
        foreach (var binding in bindings)
        {
            if (!binding.Has_Index() || binding.Index < 0)
                continue;

            var name = ResolveName(nameByIndex, binding.NameIndex);
            if (!string.IsNullOrEmpty(name))
                info.ConstantBufferBindings.TryAdd(binding.Index, name);
        }
    }

    private static void AddConstantBuffers(
        ShaderSubProgramInfo info,
        IEnumerable<IConstantBuffer> buffers,
        IReadOnlyDictionary<int, string> nameByIndex)
    {
        foreach (var cb in buffers)
        {
            var cbName = ResolveName(nameByIndex, cb.NameIndex);
            if (string.IsNullOrEmpty(cbName))
                continue;

            var into = new ShaderConstantBufferInfo
            {
                Name = cbName,
                Size = cb.Size,
                Partial = cb.Has_IsPartialCB() && cb.IsPartialCB,
            };
            AddMatrices(into, cb.MatrixParams, nameByIndex);
            AddVectors(into, cb.VectorParams, nameByIndex);

            var existing = info.ConstantBuffers.Find(x => x.Name == into.Name);
            if (existing is null)
            {
                info.ConstantBuffers.Add(into);
                continue;
            }

            existing.Size = Math.Max(existing.Size, into.Size);
            existing.Partial |= into.Partial;
            foreach (var member in into.Members)
            {
                if (!existing.Members.Exists(x => x.Name == member.Name && x.Offset == member.Offset))
                    existing.Members.Add(member);
            }
        }
    }

    private static ShaderConstantBufferInfo? BuildGlobalsFromTopLevel(
        IEnumerable<IVectorParameter> vectors,
        IEnumerable<IMatrixParameter> matrices,
        IReadOnlyDictionary<int, string> nameByIndex)
    {
        var buffer = new ShaderConstantBufferInfo { Name = "$Globals" };
        AddMatrices(buffer, matrices, nameByIndex);
        AddVectors(buffer, vectors, nameByIndex);
        if (buffer.Members.Count == 0)
            return null;

        buffer.Size = buffer.Members.Max(m => m.Offset) + 16;
        return buffer;
    }

    private static void AddVectors(
        ShaderConstantBufferInfo buffer,
        IEnumerable<IVectorParameter> vectors,
        IReadOnlyDictionary<int, string> nameByIndex)
    {
        foreach (var v in vectors)
        {
            var name = ResolveName(nameByIndex, v.NameIndex);
            if (string.IsNullOrEmpty(name) || v.OffsetInConstantBuffer < 0)
                continue;

            buffer.Members.Add(new ShaderConstantBufferMember
            {
                Name = name,
                Offset = v.OffsetInConstantBuffer,
                Type = v.Type,
                Dim = v.Dim > 0 ? v.Dim : 1,
                ArraySize = Math.Max(0, v.ArraySize),
                RowCount = 1,
                IsMatrix = false,
            });
        }
    }

    private static void AddMatrices(
        ShaderConstantBufferInfo buffer,
        IEnumerable<IMatrixParameter> matrices,
        IReadOnlyDictionary<int, string> nameByIndex)
    {
        foreach (var m in matrices)
        {
            var name = ResolveName(nameByIndex, m.NameIndex);
            if (string.IsNullOrEmpty(name) || m.OffsetInConstantBuffer < 0)
                continue;

            buffer.Members.Add(new ShaderConstantBufferMember
            {
                Name = name,
                Offset = m.OffsetInConstantBuffer,
                Type = m.Type,
                Dim = 4,
                ArraySize = Math.Max(0, m.ArraySize),
                RowCount = Math.Max(1, (int)m.RowCount),
                IsMatrix = true,
            });
        }
    }

    private static void AddTextures(
        ShaderSubProgramInfo info,
        IEnumerable<ITextureParameter> textures,
        IReadOnlyDictionary<int, string> nameByIndex)
    {
        foreach (var texture in textures)
        {
            if (!texture.Has_Index())
                continue;
            if (!nameByIndex.TryGetValue(texture.NameIndex, out var name) || string.IsNullOrEmpty(name))
                continue;
            if (info.Textures.Any(t => t.Index == texture.Index))
                continue;

            info.Textures.Add(new ShaderTextureParam
            {
                Name = name,
                Index = texture.Index,
                Sampler = texture.Has_SamplerIndex() ? texture.SamplerIndex : -1,
            });
        }
    }

    private static void MergeGlobals(ShaderSubProgramInfo info, ShaderConstantBufferInfo common)
    {
        var globals = info.ConstantBuffers.Find(c => c.Name == "$Globals");
        if (globals is null)
        {
            globals = new ShaderConstantBufferInfo { Name = "$Globals", Size = common.Size };
            info.ConstantBuffers.Add(globals);
        }

        globals.Size = Math.Max(globals.Size, common.Size);
        foreach (var member in common.Members)
        {
            if (!globals.Members.Any(existing => Conflicts(member, existing)))
                globals.Members.Add(member);
        }
    }

    private static void MergeGlobalsReflection(ShaderModel model)
    {
        foreach (var pass in model.SubShaders.SelectMany(ss => ss.Passes))
        {
            var buffersBySize = pass.SubPrograms
                .SelectMany(sp => sp.ConstantBuffers)
                .Where(cb => cb.Name == "$Globals" && cb.Size > 0)
                .GroupBy(cb => cb.Size);

            foreach (var group in buffersBySize)
            {
                var members = group
                    .SelectMany(cb => cb.Members)
                    .Where(m => !string.IsNullOrEmpty(m.Name) && m.Offset >= 0 && EndOffset(m) <= group.Key)
                    .DistinctBy(m => (m.Name, m.Offset, m.Type, m.Dim, m.IsMatrix, m.RowCount, Math.Max(1, m.ArraySize)))
                    .ToArray();
                var compatible = members
                    .Where(m => !members.Any(other => !ReferenceEquals(m, other) && Conflicts(m, other)))
                    .ToArray();

                foreach (var cb in group)
                {
                    foreach (var member in compatible)
                    {
                        if (!cb.Members.Any(existing => Conflicts(member, existing)))
                            cb.Members.Add(member);
                    }
                }
            }
        }
    }

    private static bool Conflicts(ShaderConstantBufferMember left, ShaderConstantBufferMember right) =>
        left.Name == right.Name || (left.Offset < EndOffset(right) && right.Offset < EndOffset(left));

    private static long EndOffset(ShaderConstantBufferMember member)
    {
        var elements = Math.Max(1, member.ArraySize);
        var elementSize = member.IsMatrix ? Math.Max(1, member.RowCount) * 16L : Math.Clamp(member.Dim, 1, 4) * 4L;
        var stride = (elementSize + 15) / 16 * 16;
        return member.Offset + (elements - 1) * stride + elementSize;
    }

    private static string ResolveName(IReadOnlyDictionary<int, string> table, int index) =>
        table.TryGetValue(index, out var name) ? name : string.Empty;
}
