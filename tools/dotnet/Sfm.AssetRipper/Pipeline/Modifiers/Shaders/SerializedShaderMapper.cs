using AssetRipper.SourceGenerated.Classes.ClassID_48;
using AssetRipper.SourceGenerated.Extensions;
using AssetRipper.SourceGenerated.Subclasses.SerializedPass;
using AssetRipper.SourceGenerated.Subclasses.SerializedShader;
using AssetRipper.SourceGenerated.Subclasses.SerializedShaderFloatValue;
using AssetRipper.SourceGenerated.Subclasses.SerializedShaderRTBlendState;
using AssetRipper.SourceGenerated.Subclasses.SerializedShaderState;
using AssetRipper.SourceGenerated.Subclasses.SerializedStencilOp;
using AssetRipper.SourceGenerated.Subclasses.SerializedTagMap;
using ShaderRipper;
using ShaderRipper.Data;
using RipperShader = ShaderRipper.Data.Shader;

namespace Sfm.AssetRipper.Pipeline.Modifiers.Shaders;

/// <summary>
/// Maps an AssetRipper <see cref="IShader"/> ShaderLab envelope (properties, subshaders,
/// passes, render states, stencil/blend blocks, and tags) onto ShaderRipper's <see cref="RipperShader"/>.
/// </summary>
internal static class SerializedShaderMapper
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

        DxbcBlobExtractor.PopulatePayloads(shader, mapped);

        return mapped.Platforms.Length > 0 || parsed.SubShaders.Count > 0 ? mapped : null;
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
        ShaderSubProgramMapper.PopulateSubPrograms(serializedPass, pass, nameByIndex, hasShaderKeywords);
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
}
