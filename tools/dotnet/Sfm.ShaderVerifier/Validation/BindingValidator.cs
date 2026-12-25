using Sfm.Common.Models;
using Sfm.UnityShaderCompiler;
using Vortice.Direct3D;

namespace Sfm.ShaderVerifier.Validation;

public static class BindingValidator
{
    public static bool IsSignedInt(ShaderVariableType type) =>
        type is ShaderVariableType.Int or ShaderVariableType.Minint12 or ShaderVariableType.Minint16 or ShaderVariableType.Int16;

    public static bool IsUnsignedInt(ShaderVariableType type) =>
        type is ShaderVariableType.UInt or ShaderVariableType.Minuint16 or ShaderVariableType.UInt16 or ShaderVariableType.UInt8;

    public static bool IsIntegerOrBool(ShaderVariableType type) =>
        type == ShaderVariableType.Bool || IsSignedInt(type) || IsUnsignedInt(type);

    public static UscShaderParamType ToParamType(ShaderVariableType type) => type switch
    {
        ShaderVariableType.Bool => UscShaderParamType.Bool,
        ShaderVariableType.Minint12 or ShaderVariableType.Minint16 or ShaderVariableType.Int16 => UscShaderParamType.Short,
        ShaderVariableType.Int => UscShaderParamType.Int,
        ShaderVariableType.UInt or ShaderVariableType.Minuint16 or ShaderVariableType.UInt16 or ShaderVariableType.UInt8 => UscShaderParamType.UInt,
        ShaderVariableType.Minfloat16 or ShaderVariableType.Minfloat10 or ShaderVariableType.Minfloat8 or ShaderVariableType.Float16 => UscShaderParamType.Half,
        _ => UscShaderParamType.Float,
    };

    public static CompiledStageBindings ToStageBindings(ShaderStageParams? stageParams)
    {
        var bindings = new CompiledStageBindings();
        if (stageParams is null)
            return bindings;

        var slotMap = new Dictionary<string, int>(StringComparer.Ordinal);
        if (stageParams.CbBindings is not null)
        {
            foreach (var cb in stageParams.CbBindings)
                slotMap[cb.Name] = cb.CbSlot;
        }

        if (stageParams.ConstantBuffers is not null)
        {
            foreach (var cb in stageParams.ConstantBuffers)
            {
                var layout = new ShaderCbLayout
                {
                    Name = cb.Name,
                    Size = cb.Size,
                    Slot = slotMap.TryGetValue(cb.Name, out var slot) ? slot : -1,
                };

                if (cb.Fields is not null)
                {
                    foreach (var field in cb.Fields)
                    {
                        layout.Vars.Add(new ShaderVarBinding(
                            field.Name,
                            field.Offset,
                            IsMatrix: false,
                            Math.Max(1, field.Rows),
                            Math.Max(1, field.Cols),
                            Math.Max(0, field.ArraySize),
                            field.Type is { } ft ? (UscShaderParamType)ft : null));
                    }
                }

                if (cb.Matrices is not null)
                {
                    foreach (var matrix in cb.Matrices)
                    {
                        layout.Vars.Add(new ShaderVarBinding(
                            matrix.Name,
                            matrix.Offset,
                            IsMatrix: true,
                            Math.Max(1, matrix.Rows),
                            Math.Max(1, matrix.Cols),
                            Math.Max(0, matrix.ArraySize),
                            matrix.Type is { } mt ? (UscShaderParamType)mt : null));
                    }
                }

                bindings.ConstantBuffers[cb.Name] = layout;
            }
        }

        if (stageParams.Textures is not null)
        {
            foreach (var tex in stageParams.Textures)
            {
                bindings.Textures.Add(new ShaderTexSlot(
                    tex.Name,
                    tex.BindPoint ?? tex.TSlot,
                    tex.SamplerBindPoint ?? tex.SSlot));
            }
        }

        if (stageParams.Buffers is not null)
        {
            foreach (var buf in stageParams.Buffers)
                bindings.Buffers.Add(new ShaderBufferSlot(buf.Name, buf.BindPoint ?? buf.Slot));
        }

        if (stageParams.Uavs is not null)
        {
            foreach (var uav in stageParams.Uavs)
                bindings.Uavs.Add(new ShaderUavSlot(uav.Name, uav.BindPoint ?? uav.Slot));
        }

        return bindings;
    }

    public static List<string> CheckMaterialBindingLiveness(
        CompiledStageBindings origVs,
        CompiledStageBindings origPs,
        CompiledStageBindings newVs,
        CompiledStageBindings newPs,
        IReadOnlyDictionary<string, ShaderContractProperty> propHints) =>
        CheckMaterialBindingLiveness(
            [("VS", origVs, newVs), ("PS", origPs, newPs)],
            propHints);

    public static List<string> CheckMaterialBindingLiveness(
        IReadOnlyList<(string Stage, CompiledStageBindings Orig, CompiledStageBindings New)> stages,
        IReadOnlyDictionary<string, ShaderContractProperty> propHints)
    {
        var issues = new List<string>();
        var newTextures = new HashSet<string>(StringComparer.Ordinal);
        var newBuffers = new HashSet<string>(StringComparer.Ordinal);
        var newUavs = new HashSet<string>(StringComparer.Ordinal);
        var newVars = new HashSet<string>(StringComparer.Ordinal);

        foreach (var (_, _, recompiled) in stages)
        {
            foreach (var t in recompiled.Textures)
                newTextures.Add(t.Name);
            foreach (var b in recompiled.Buffers)
                newBuffers.Add(b.Name);
            foreach (var u in recompiled.Uavs)
                newUavs.Add(u.Name);
            foreach (var cb in recompiled.ConstantBuffers.Values)
            {
                foreach (var v in cb.Vars)
                    newVars.Add(v.Name);
            }
        }

        var reportedTextures = new HashSet<string>(StringComparer.Ordinal);
        var reportedBuffers = new HashSet<string>(StringComparer.Ordinal);
        var reportedUavs = new HashSet<string>(StringComparer.Ordinal);
        var reportedVars = new HashSet<string>(StringComparer.Ordinal);

        foreach (var (stage, orig, _) in stages)
        {
            foreach (var t in orig.Textures)
            {
                if (t.Name.StartsWith("unity_", StringComparison.OrdinalIgnoreCase))
                    continue;
                if (!newTextures.Contains(t.Name) && reportedTextures.Add(t.Name))
                    issues.Add($"{stage} missing texture '{t.Name}' (present in original DXBC)");
            }

            foreach (var b in orig.Buffers)
            {
                if (b.Name.StartsWith("unity_", StringComparison.OrdinalIgnoreCase))
                    continue;
                if (!newBuffers.Contains(b.Name) && reportedBuffers.Add(b.Name))
                    issues.Add($"{stage} missing buffer '{b.Name}' (present in original DXBC)");
            }

            foreach (var u in orig.Uavs)
            {
                if (u.Name.StartsWith("unity_", StringComparison.OrdinalIgnoreCase))
                    continue;
                if (!newUavs.Contains(u.Name) && reportedUavs.Add(u.Name))
                    issues.Add($"{stage} missing UAV '{u.Name}' (present in original DXBC)");
            }

            foreach (var cb in orig.ConstantBuffers.Values)
            {
                foreach (var v in cb.Vars)
                {
                    if (propHints.ContainsKey(v.Name) && !newVars.Contains(v.Name) && reportedVars.Add(v.Name))
                        issues.Add($"{stage} missing material property '{v.Name}' (present in original DXBC)");
                }
            }
        }

        return issues;
    }

    public static List<string> CheckComputeBindingLiveness(
        CompiledStageBindings origCs,
        CompiledStageBindings newCs) =>
        CheckMaterialBindingLiveness(
            [("CS", origCs, newCs)],
            new Dictionary<string, ShaderContractProperty>(StringComparer.Ordinal));

    public static List<string> CollectBindingHints(
        CompiledStageBindings origVs,
        CompiledStageBindings newVs,
        CompiledStageBindings origPs,
        CompiledStageBindings newPs) =>
        CollectBindingHints([("VS", origVs, newVs), ("PS", origPs, newPs)]);

    public static List<string> CollectBindingHints(
        IReadOnlyList<(string Stage, CompiledStageBindings Orig, CompiledStageBindings New)> stages)
    {
        var hints = new List<string>();
        foreach (var (stage, orig, recompiled) in stages)
            AppendStageDiff(stage, orig, recompiled, hints);
        return hints;
    }

    private static HashSet<string> CollectVarNames(CompiledStageBindings stage)
    {
        var set = new HashSet<string>(StringComparer.Ordinal);
        foreach (var cb in stage.ConstantBuffers.Values)
        {
            foreach (var v in cb.Vars)
                set.Add(v.Name);
        }

        return set;
    }

    private static void AppendStageDiff(
        string stage,
        CompiledStageBindings orig,
        CompiledStageBindings recompiled,
        List<string> hints)
    {
        var origTextures = orig.Textures.Select(t => t.Name).ToHashSet(StringComparer.Ordinal);
        var newTextures = recompiled.Textures.Select(t => t.Name).ToHashSet(StringComparer.Ordinal);
        AppendDiffSet(hints, $"{stage} orig-only textures", origTextures, newTextures);
        AppendDiffSet(hints, $"{stage} new-only textures", newTextures, origTextures);

        var origBuffers = orig.Buffers.Select(b => b.Name).ToHashSet(StringComparer.Ordinal);
        var newBuffers = recompiled.Buffers.Select(b => b.Name).ToHashSet(StringComparer.Ordinal);
        AppendDiffSet(hints, $"{stage} orig-only buffers", origBuffers, newBuffers);
        AppendDiffSet(hints, $"{stage} new-only buffers", newBuffers, origBuffers);

        var origUavs = orig.Uavs.Select(u => u.Name).ToHashSet(StringComparer.Ordinal);
        var newUavs = recompiled.Uavs.Select(u => u.Name).ToHashSet(StringComparer.Ordinal);
        AppendDiffSet(hints, $"{stage} orig-only uavs", origUavs, newUavs);
        AppendDiffSet(hints, $"{stage} new-only uavs", newUavs, origUavs);

        var origVars = CollectVarNames(orig);
        var newVars = CollectVarNames(recompiled);
        AppendDiffSet(hints, $"{stage} orig-only uniforms", origVars, newVars);
        AppendDiffSet(hints, $"{stage} new-only uniforms", newVars, origVars);
    }

    private static void AppendDiffSet(
        List<string> hints,
        string label,
        HashSet<string> primary,
        HashSet<string> other)
    {
        var diff = primary.Where(x => !other.Contains(x)).OrderBy(x => x, StringComparer.Ordinal).ToList();
        if (diff.Count > 0)
            hints.Add($"{label}: {string.Join(", ", diff)}");
    }
}
