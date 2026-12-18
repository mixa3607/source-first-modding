using AssetRipper.SourceGenerated.Classes.ClassID_48;
using AssetRipper.SourceGenerated.Extensions;
using AssetRipper.SourceGenerated.Subclasses.BufferBindingParameter;
using AssetRipper.SourceGenerated.Subclasses.ConstantBuffer;
using AssetRipper.SourceGenerated.Subclasses.MatrixParameter;
using AssetRipper.SourceGenerated.Subclasses.SerializedPass;
using AssetRipper.SourceGenerated.Subclasses.SerializedPlayerSubProgram;
using AssetRipper.SourceGenerated.Subclasses.SerializedProgram;
using AssetRipper.SourceGenerated.Subclasses.SerializedProgramParameters;
using AssetRipper.SourceGenerated.Subclasses.SerializedShader;
using AssetRipper.SourceGenerated.Subclasses.SerializedShaderFloatValue;
using AssetRipper.SourceGenerated.Subclasses.SerializedShaderRTBlendState;
using AssetRipper.SourceGenerated.Subclasses.SerializedShaderState;
using AssetRipper.SourceGenerated.Subclasses.SerializedStencilOp;
using AssetRipper.SourceGenerated.Subclasses.SerializedSubProgram;
using AssetRipper.SourceGenerated.Subclasses.SerializedTagMap;
using AssetRipper.SourceGenerated.Subclasses.TextureParameter;
using AssetRipper.SourceGenerated.Subclasses.VectorParameter;
using ShaderRipper;
using ShaderRipper.Data;
using ShaderRipper.Game;
using RipperShader = ShaderRipper.Data.Shader;

namespace Sfm.AssetRipper.Pipeline.Modifiers.Shaders;

/// <summary>
/// Maps an AssetRipper <see cref="IShader"/> directly onto ShaderRipper's native
/// <see cref="RipperShader"/> representation and extracts its non-DXIL DXBC containers.
/// </summary>
internal static class ShaderModelBridge
{
    public static RipperShader? TryBuild(IShader shader)
    {
        if (!shader.Has_ParsedForm())
            return null;

        var form = shader.ParsedForm;
        var name = !string.IsNullOrEmpty(form.Name_R.String)
            ? form.Name_R.String
            : shader.Name_R.String;
        if (string.IsNullOrEmpty(name))
            return null;

        var parsed = ReadParsedForm(form, name);
        var mapped = new RipperShader
        {
            PathId = shader.PathID,
            Name = name,
            ParsedForm = parsed,
        };

        ReadPayloads(shader, mapped);

        return mapped.Platforms.Length > 0 || parsed.SubShaders.Count > 0 ? mapped : null;
    }

    public static List<byte[]> ExtractDxbcContainers(RipperShader shader)
    {
        var containers = new List<byte[]>();
        if (shader.Platforms.Length == 0 || shader.CompressedBlob.Length == 0)
            return containers;

        var hasGpuProgramTypes = shader.ParsedForm.SubShaders
            .SelectMany(ss => ss.Passes)
            .SelectMany(p => p.SubPrograms)
            .Any(sp => sp.GpuProgramType != 0);
        var sharedBlobIndices = hasGpuProgramTypes
            ? null
            : GameExport.PassMaps(shader).spOf.Keys.ToList();

        for (var pi = 0; pi < shader.Platforms.Length; pi++)
        {
            var info = Platforms.Get((int)shader.Platforms[pi]);
            if (info is not { Format: "dxbc" })
                continue;

            byte[] decoded;
            try
            {
                decoded = BlobTool.DecodeBlob(shader, pi);
            }
            catch
            {
                continue;
            }

            if (decoded.Length == 0)
                continue;

            var usedBlobIndices = hasGpuProgramTypes
                ? GameExport.PassMaps(shader, pi).spOf.Keys.ToList()
                : sharedBlobIndices;

            foreach (var slot in BlobTool.DecodeSlots(decoded, usedBlobIndices))
            {
                if (slot.DxbcSize <= 0 || slot.DxbcOffset + slot.DxbcSize > decoded.Length)
                    continue;

                var container = new byte[slot.DxbcSize];
                Array.Copy(decoded, slot.DxbcOffset, container, 0, slot.DxbcSize);
                if (!BlobTool.HasDxilChunk(container))
                    containers.Add(container);
            }
        }

        return containers;
    }

    private static ParsedForm ReadParsedForm(ISerializedShader form, string name)
    {
        var parsed = new ParsedForm
        {
            Name = name,
            FallbackName = form.FallbackName.String,
            CustomEditorName = form.CustomEditorName.String,
        };

        if (form.Has_KeywordNames())
        {
            foreach (var keyword in form.KeywordNames)
                parsed.KeywordNames.Add(keyword.String);
        }

        if (form.Has_KeywordFlags())
        {
            foreach (var flag in form.KeywordFlags)
                parsed.KeywordFlags.Add(flag);
        }

        foreach (var dep in form.Dependencies)
        {
            var mapped = new ShaderDependency
            {
                From = dep.From.String,
                To = dep.To.String,
            };
            if (mapped.Ref.Length > 0)
                parsed.Dependencies.Add(mapped);
        }

        foreach (var prop in form.PropInfo.Props)
        {
            if (string.IsNullOrEmpty(prop.Name.String))
                continue;

            parsed.Props.Add(new Property
            {
                Name = prop.Name.String,
                Description = prop.Description.String,
                Flags = (int)prop.Flags,
                Type = prop.Type,
                DefValue = [prop.DefValue_0_, prop.DefValue_1_, prop.DefValue_2_, prop.DefValue_3_],
                DefTextureName = prop.DefTexture.DefaultName.String,
                DefTextureDim = prop.DefTexture.TexDim,
            });
        }

        var hasShaderKeywords = form.Has_KeywordNames();
        foreach (var subShader in form.SubShaders)
        {
            var sub = new SubShader { LOD = subShader.LOD };
            ReadTags(subShader.Tags, sub.Tags);

            foreach (var serializedPass in subShader.Passes)
                sub.Passes.Add(ReadPass(serializedPass, hasShaderKeywords));

            parsed.SubShaders.Add(sub);
        }

        return parsed;
    }

    private static void ReadPayloads(IShader shader, RipperShader into)
    {
        if (!shader.Has_CompressedBlob() || shader.CompressedBlob.Length == 0 || !shader.Has_Platforms())
            return;

        var count = shader.Platforms.Count;
        if (count == 0)
            return;

        var nested = shader.Has_CompressedLengths_AssetList_AssetList_UInt32();
        var platforms = new List<uint>(count);
        var offsets = new List<uint[]>(count);
        var compressedLengths = new List<uint[]>(count);
        var decompressedLengths = new List<uint[]>(count);

        for (var i = 0; i < count; i++)
        {
            var off = ReadPlatformTable(shader, i, nested, TableKind.Offsets);
            var clen = ReadPlatformTable(shader, i, nested, TableKind.CompressedLengths);
            var dlen = ReadPlatformTable(shader, i, nested, TableKind.DecompressedLengths);
            if (off.Length == 0 || clen.Length == 0 || dlen.Length == 0)
                continue;

            platforms.Add(shader.Platforms[i]);
            offsets.Add(off);
            compressedLengths.Add(clen);
            decompressedLengths.Add(dlen);
        }

        if (platforms.Count == 0)
            return;

        into.Platforms = [.. platforms];
        into.Offsets = [.. offsets];
        into.CompressedLengths = [.. compressedLengths];
        into.DecompressedLengths = [.. decompressedLengths];
        into.CompressedBlob = shader.CompressedBlob;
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
        return flat is not null && platformIndex >= 0 && platformIndex < flat.Count
            ? [flat[platformIndex]]
            : [];
    }

    private static Pass ReadPass(ISerializedPass serializedPass, bool hasShaderKeywords)
    {
        var pass = new Pass
        {
            StateName = !string.IsNullOrEmpty(serializedPass.State.Name_R.String)
                ? serializedPass.State.Name_R.String
                : serializedPass.Name_R.String,
            Kind = (ShaderPassKind)serializedPass.Type,
            GrabTextureName = serializedPass.TextureName.String,
            UsePassName = serializedPass.UseName.String,
            ProgramMask = serializedPass.ProgramMask,
        };

        ReadState(serializedPass.State, pass);

        // Unity stores a Pass's Tags{} block on m_State.m_Tags; any pass-level tags override state tags.
        ReadTags(serializedPass.State.Tags, pass.Tags);
        MergeOverridingTags(serializedPass.Tags, pass.Tags);

        var nameByIndex = ReadNameIndices(serializedPass, pass);
        ReadSubPrograms(serializedPass, pass, nameByIndex, hasShaderKeywords);
        return pass;
    }

    private static Dictionary<int, string> ReadNameIndices(ISerializedPass serializedPass, Pass into)
    {
        var byIndex = new Dictionary<int, string>(serializedPass.NameIndices.Count);
        for (var i = 0; i < serializedPass.NameIndices.Count; i++)
        {
            var entry = serializedPass.NameIndices.GetPair(i);
            var name = entry.Key.String;
            if (string.IsNullOrEmpty(name))
                continue;

            into.NameIndices[name] = entry.Value;
            byIndex[entry.Value] = name;
        }

        return byIndex;
    }

    private static void ReadState(ISerializedShaderState state, Pass into)
    {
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
            var blend = new BlendState();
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

    private static StencilOp ReadStencilOp(ISerializedStencilOp source)
    {
        var op = new StencilOp();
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

    private static void MergeOverridingTags(SerializedTagMap map, List<(string k, string v)> into)
    {
        for (var i = 0; i < map.Tags.Count; i++)
        {
            var kvp = map.Tags.GetPair(i);
            var key = kvp.Key.String;
            if (string.IsNullOrEmpty(key))
                continue;

            var value = kvp.Value.String;
            var existingIdx = into.FindIndex(x => x.k.Equals(key, StringComparison.OrdinalIgnoreCase));
            if (existingIdx >= 0)
                into[existingIdx] = (key, value);
            else
                into.Add((key, value));
        }
    }

    private static void ReadSubPrograms(
        ISerializedPass serializedPass,
        Pass into,
        IReadOnlyDictionary<int, string> nameByIndex,
        bool hasShaderKeywords)
    {
        (ISerializedProgram Program, string Stage)[] stages =
        [
            (serializedPass.ProgVertex, "Vertex"),
            (serializedPass.ProgFragment, "Fragment"),
            (serializedPass.ProgGeometry, "Geometry"),
            (serializedPass.ProgHull, "Hull"),
            (serializedPass.ProgDomain, "Domain"),
        ];

        foreach (var (program, stageName) in stages)
        {
            var commonParams = program.Has_CommonParameters() ? program.CommonParameters : null;

            var hasPlayerVariants = false;
            foreach (var (variant, parameterIndex) in EnumeratePlayerVariants(program))
            {
                hasPlayerVariants = true;
                var sub = new SubProgram
                {
                    Stage = stageName,
                    BlobIndex = (int)variant.BlobIndex,
                    GpuProgramType = variant.GpuProgramType,
                    ParameterBlobIndex = parameterIndex,
                };
                foreach (var kw in variant.KeywordIndices)
                    sub.KeywordIndices.Add(kw);
                if (commonParams is not null)
                    ApplyProgramParameters(sub, commonParams, nameByIndex);
                into.SubPrograms.Add(sub);
            }

            if (hasPlayerVariants)
                continue;

            foreach (var sp in program.SubPrograms)
            {
                var sub = new SubProgram
                {
                    Stage = stageName,
                    BlobIndex = (int)sp.BlobIndex,
                    GpuProgramType = sp.GpuProgramType,
                    ParameterBlobIndex = -1,
                };

                ReadLegacyKeywords(sp, sub, nameByIndex, hasShaderKeywords);
                ReadLegacyParameters(sp, sub, nameByIndex);
                if (commonParams is not null)
                    ApplyProgramParameters(sub, commonParams, nameByIndex);
                into.SubPrograms.Add(sub);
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
        SubProgram into,
        IReadOnlyDictionary<int, string> nameByIndex,
        bool hasShaderKeywords)
    {
        if (sp.Has_KeywordIndices())
        {
            // Unity 2021.2+ indexes ParsedForm.KeywordNames; Unity 5.5-2018.4 indexed Pass.NameIndices.
            if (hasShaderKeywords)
            {
                foreach (var kw in sp.KeywordIndices)
                    into.KeywordIndices.Add(kw);
            }
            else
            {
                AddPassKeywords(into, sp.KeywordIndices, nameByIndex);
            }

            return;
        }

        if (sp.Has_GlobalKeywordIndices())
            AddPassKeywords(into, sp.GlobalKeywordIndices, nameByIndex);

        if (sp.Has_LocalKeywordIndices())
            AddPassKeywords(into, sp.LocalKeywordIndices, nameByIndex);
    }

    private static void AddPassKeywords(
        SubProgram into,
        IEnumerable<ushort> indices,
        IReadOnlyDictionary<int, string> nameByIndex)
    {
        into.PassKeywords ??= [];
        foreach (var index in indices)
        {
            if (nameByIndex.TryGetValue(index, out var keyword)
                && !string.IsNullOrEmpty(keyword)
                && !into.PassKeywords.Contains(keyword))
            {
                into.PassKeywords.Add(keyword);
            }
        }
    }

    private static void ReadLegacyParameters(
        ISerializedSubProgram sp,
        SubProgram into,
        IReadOnlyDictionary<int, string> nameByIndex)
    {
        if (sp.Has_Parameters())
        {
            ApplyProgramParameters(into, sp.Parameters, nameByIndex);
            return;
        }

        if (sp.Has_ConstantBufferBindings())
            AddConstantBufferBindings(into, sp.ConstantBufferBindings, nameByIndex);

        if (sp.Has_ConstantBuffers())
            AddConstantBuffers(into, sp.ConstantBuffers, nameByIndex);

        if (!into.ConstantBuffers.Exists(cb => cb.IsGlobals) && (sp.Has_VectorParams() || sp.Has_MatrixParams()))
        {
            AddTopLevelGlobalsFallback(
                into,
                sp.Has_VectorParams() ? sp.VectorParams : [],
                sp.Has_MatrixParams() ? sp.MatrixParams : [],
                nameByIndex);
        }

        if (sp.Has_TextureParams())
            AddTextures(into, sp.TextureParams, nameByIndex);
    }

    private static void ApplyProgramParameters(
        SubProgram into,
        ISerializedProgramParameters parameters,
        IReadOnlyDictionary<int, string> nameByIndex)
    {
        AddConstantBufferBindings(into, parameters.ConstantBufferBindings, nameByIndex);
        AddConstantBuffers(into, parameters.ConstantBuffers, nameByIndex);

        if (parameters.Has_VectorParams() || parameters.Has_MatrixParams())
        {
            AddTopLevelGlobalsFallback(
                into,
                parameters.Has_VectorParams() ? parameters.VectorParams : [],
                parameters.Has_MatrixParams() ? parameters.MatrixParams : [],
                nameByIndex);
        }

        AddTextures(into, parameters.TextureParams, nameByIndex);
    }

    private static void AddConstantBufferBindings(
        SubProgram into,
        IEnumerable<IBufferBindingParameter> bindings,
        IReadOnlyDictionary<int, string> nameByIndex)
    {
        foreach (var binding in bindings)
        {
            if (!binding.Has_Index() || binding.Index < 0)
                continue;

            var name = ResolveName(nameByIndex, binding.NameIndex);
            if (!string.IsNullOrEmpty(name))
                into.ConstantBufferBindings.TryAdd(binding.Index, name);
        }
    }

    private static void AddConstantBuffers(
        SubProgram into,
        IEnumerable<IConstantBuffer> buffers,
        IReadOnlyDictionary<int, string> nameByIndex)
    {
        foreach (var cb in buffers)
        {
            var resolved = ResolveName(nameByIndex, cb.NameIndex);
            var cbName = !string.IsNullOrEmpty(resolved) ? resolved : $"cb#{cb.NameIndex}";
            if (cbName == "cb#0")
                continue;

            var buffer = new AssetConstantBuffer
            {
                Name = cbName,
                Size = cb.Size,
                Partial = cb.Has_IsPartialCB() && cb.IsPartialCB,
            };
            AddMatrices(buffer, cb.MatrixParams, nameByIndex);
            AddVectors(buffer, cb.VectorParams, nameByIndex);

            var existing = into.ConstantBuffers.Find(x => x.Name == buffer.Name);
            if (existing is null)
            {
                into.ConstantBuffers.Add(buffer);
                continue;
            }

            existing.Size = Math.Max(existing.Size, buffer.Size);
            existing.Partial |= buffer.Partial;
            foreach (var member in buffer.Members)
            {
                if (!existing.Members.Exists(x => x.Name == member.Name && x.Offset == member.Offset))
                    existing.Members.Add(member);
            }
        }
    }

    private static void AddTopLevelGlobalsFallback(
        SubProgram into,
        IEnumerable<IVectorParameter> vectors,
        IEnumerable<IMatrixParameter> matrices,
        IReadOnlyDictionary<int, string> nameByIndex)
    {
        var buffer = new AssetConstantBuffer { Name = "$Globals" };
        AddMatrices(buffer, matrices, nameByIndex);
        AddVectors(buffer, vectors, nameByIndex);
        if (buffer.Members.Count == 0)
            return;

        var estimatedSize = buffer.Members.Max(EstimateMemberEnd);
        var existing = into.ConstantBuffers.Find(static cb => cb.IsGlobals);
        if (existing is null)
        {
            buffer.Size = estimatedSize;
            into.ConstantBuffers.Add(buffer);
            return;
        }

        existing.Size = Math.Max(existing.Size, estimatedSize);
        foreach (var member in buffer.Members)
        {
            if (!existing.Members.Exists(x => x.Name == member.Name && x.Offset == member.Offset))
                existing.Members.Add(member);
        }
    }

    private static int EstimateMemberEnd(AssetCbMember member)
    {
        var elementBytes = member.IsMatrix
            ? Math.Max(1, member.RowCount) * 16
            : Math.Max(1, member.Dim) * 4;
        var stride = member.IsMatrix || member.ArraySize > 1
            ? (elementBytes + 15) / 16 * 16
            : elementBytes;
        var totalBytes = stride * Math.Max(1, member.ArraySize);
        return (member.Offset + totalBytes + 15) / 16 * 16;
    }

    private static void AddVectors(
        AssetConstantBuffer buffer,
        IEnumerable<IVectorParameter> vectors,
        IReadOnlyDictionary<int, string> nameByIndex)
    {
        foreach (var v in vectors)
        {
            var name = ResolveName(nameByIndex, v.NameIndex);
            if (string.IsNullOrEmpty(name) || v.OffsetInConstantBuffer < 0)
                continue;

            buffer.Members.Add(new AssetCbMember
            {
                Name = name,
                Offset = v.OffsetInConstantBuffer,
                Type = v.Type,
                Dim = v.Dim,
                ArraySize = Math.Max(0, v.ArraySize),
            });
        }
    }

    private static void AddMatrices(
        AssetConstantBuffer buffer,
        IEnumerable<IMatrixParameter> matrices,
        IReadOnlyDictionary<int, string> nameByIndex)
    {
        foreach (var m in matrices)
        {
            var name = ResolveName(nameByIndex, m.NameIndex);
            if (string.IsNullOrEmpty(name) || m.OffsetInConstantBuffer < 0)
                continue;

            buffer.Members.Add(new AssetCbMember
            {
                Name = name,
                Offset = m.OffsetInConstantBuffer,
                Type = m.Type,
                RowCount = m.RowCount,
                ArraySize = Math.Max(0, m.ArraySize),
                IsMatrix = true,
            });
        }
    }

    private static void AddTextures(
        SubProgram into,
        IEnumerable<ITextureParameter> textures,
        IReadOnlyDictionary<int, string> nameByIndex)
    {
        foreach (var texture in textures)
        {
            if (!texture.Has_Index())
                continue;
            if (!nameByIndex.TryGetValue(texture.NameIndex, out var name) || string.IsNullOrEmpty(name))
                continue;
            if (into.TextureParams.Exists(t => t.Index == texture.Index))
                continue;

            var sampler = texture.Has_SamplerIndex() ? texture.SamplerIndex : -1;
            into.TextureParams.Add((name, texture.Index, sampler));
        }
    }

    private static string ResolveName(IReadOnlyDictionary<int, string> table, int index) =>
        table.TryGetValue(index, out var name) ? name : string.Empty;
}
