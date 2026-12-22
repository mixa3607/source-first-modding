using Sfm.ShaderVerifier.Models;
using Sfm.UnityShaderCompiler;

namespace Sfm.ShaderVerifier.Validation;

public static class BindingValidator
{
    public static CompiledStageBindings ToStageBindings(ContractStageParams? stageParams)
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
                            Math.Max(0, field.ArraySize)));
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
                            Math.Max(0, matrix.ArraySize)));
                    }
                }

                bindings.ConstantBuffers[cb.Name] = layout;
            }
        }

        if (stageParams.Textures is not null)
        {
            foreach (var tex in stageParams.Textures)
                bindings.Textures.Add(new ShaderTexSlot(tex.Name, tex.TSlot, tex.SSlot));
        }

        return bindings;
    }

    public static List<string> CheckMaterialBindingLiveness(
        CompiledStageBindings origVs,
        CompiledStageBindings origPs,
        CompiledStageBindings newVs,
        CompiledStageBindings newPs,
        IReadOnlyDictionary<string, ContractProperty> propHints)
    {
        var issues = new List<string>();
        var newTextures = new HashSet<string>(StringComparer.Ordinal);
        foreach (var t in newVs.Textures)
            newTextures.Add(t.Name);
        foreach (var t in newPs.Textures)
            newTextures.Add(t.Name);

        var reportedTextures = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (stage, orig) in new[] { ("VS", origVs), ("PS", origPs) })
        {
            foreach (var t in orig.Textures)
            {
                if (t.Name.StartsWith("unity_", StringComparison.OrdinalIgnoreCase))
                    continue;
                if (!newTextures.Contains(t.Name) && reportedTextures.Add(t.Name))
                    issues.Add($"{stage} missing texture '{t.Name}' (present in original DXBC)");
            }
        }

        var newVars = CollectVarNames(newVs, newPs);
        var reportedVars = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (stage, orig) in new[] { ("VS", origVs), ("PS", origPs) })
        {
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

    public static List<string> CollectBindingHints(
        CompiledStageBindings origVs,
        CompiledStageBindings newVs,
        CompiledStageBindings origPs,
        CompiledStageBindings newPs)
    {
        var hints = new List<string>();
        AppendStageDiff("VS", origVs, newVs, hints);
        AppendStageDiff("PS", origPs, newPs, hints);
        return hints;
    }

    private static HashSet<string> CollectVarNames(params CompiledStageBindings[] stages)
    {
        var set = new HashSet<string>(StringComparer.Ordinal);
        foreach (var stage in stages)
        {
            foreach (var cb in stage.ConstantBuffers.Values)
            {
                foreach (var v in cb.Vars)
                    set.Add(v.Name);
            }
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
