using AssetRipper.SourceGenerated.Subclasses.BufferBindingParameter;
using AssetRipper.SourceGenerated.Subclasses.ConstantBuffer;
using AssetRipper.SourceGenerated.Subclasses.MatrixParameter;
using AssetRipper.SourceGenerated.Subclasses.SerializedPass;
using AssetRipper.SourceGenerated.Subclasses.SerializedPlayerSubProgram;
using AssetRipper.SourceGenerated.Subclasses.SerializedProgram;
using AssetRipper.SourceGenerated.Subclasses.SerializedProgramParameters;
using AssetRipper.SourceGenerated.Subclasses.SerializedSubProgram;
using AssetRipper.SourceGenerated.Subclasses.TextureParameter;
using AssetRipper.SourceGenerated.Subclasses.VectorParameter;
using ShaderRipper.Data;

namespace Sfm.AssetRipper.Pipeline.Modifiers.Shaders;

/// <summary>
/// Maps GPU stage variants, keyword indices, constant-buffer layouts, and texture bindings
/// from an AssetRipper <see cref="ISerializedPass"/> onto ShaderRipper <see cref="SubProgram"/> entries.
/// </summary>
internal static class ShaderSubProgramMapper
{
    public static void PopulateSubPrograms(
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
