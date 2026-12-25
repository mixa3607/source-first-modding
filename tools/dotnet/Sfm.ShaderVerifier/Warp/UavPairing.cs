using Sfm.ShaderVerifier.Validation;
using Sfm.UnityShaderCompiler;
using Vortice.Direct3D;

namespace Sfm.ShaderVerifier.Warp;

internal sealed record PairedUavSpec(
    string LogicalName,
    int OrigSlot,
    int NewSlot,
    ReflectedUavBinding OrigReflection,
    ReflectedUavBinding NewReflection,
    IReadOnlyList<ReflectedBufferField>? EffectiveStructFields,
    int EffectiveComponentCount);

internal sealed record SharedSrvMetadata(
    IReadOnlyList<ReflectedBufferField>? StructFields,
    int? ComponentCount);

internal static class UavPairing
{
    public static bool TryPairUavs(
        CompiledStageBindings origBindings,
        StageReflectionInfo origRefl,
        CompiledStageBindings newBindings,
        StageReflectionInfo newRefl,
        out List<PairedUavSpec> pairs,
        out string? error)
    {
        pairs = [];
        error = null;

        if (origRefl.Uavs.Count == 0 && newRefl.Uavs.Count == 0)
            return true;

        var origMap = BuildNamedUavList(origBindings, origRefl);
        var newMap = BuildNamedUavList(newBindings, newRefl);

        var matchedNew = new HashSet<int>();
        var unmatchedOrig = new List<(string Name, bool IsSynthetic, ReflectedUavBinding Refl)>();

        foreach (var orig in origMap)
        {
            var matchIdx = newMap.FindIndex(n =>
                !matchedNew.Contains(n.Refl.Slot) &&
                string.Equals(n.Name, orig.Name, StringComparison.Ordinal));

            if (matchIdx >= 0)
            {
                var matched = newMap[matchIdx];
                matchedNew.Add(matched.Refl.Slot);
                if (!TryValidatePair(orig.Name, orig.Refl, matched.Refl, out var spec, out error))
                    return false;
                pairs.Add(spec!);
            }
            else
            {
                unmatchedOrig.Add(orig);
            }
        }

        // Fallback: match remaining UAVs by slot when at least one side lacks logical names (e.g., stripped RDEF without contract Uavs).
        foreach (var orig in unmatchedOrig)
        {
            var matchIdx = newMap.FindIndex(n =>
                !matchedNew.Contains(n.Refl.Slot) &&
                n.Refl.Slot == orig.Refl.Slot &&
                (orig.IsSynthetic || n.IsSynthetic));

            if (matchIdx < 0)
            {
                error = $"Missing UAV '{orig.Name}' (orig slot u{orig.Refl.Slot}) in candidate shader";
                return false;
            }

            var matched = newMap[matchIdx];
            matchedNew.Add(matched.Refl.Slot);
            var effectiveName = !orig.IsSynthetic ? orig.Name : matched.Name;
            if (!TryValidatePair(effectiveName, orig.Refl, matched.Refl, out var spec, out error))
                return false;
            pairs.Add(spec!);
        }

        foreach (var n in newMap)
        {
            if (!matchedNew.Contains(n.Refl.Slot))
            {
                error = $"Unexpected extra UAV '{n.Name}' (candidate slot u{n.Refl.Slot}) not present in original shader";
                return false;
            }
        }

        pairs.Sort((a, b) => a.OrigSlot.CompareTo(b.OrigSlot));
        return true;
    }

    public static Dictionary<string, SharedSrvMetadata> BuildSharedSrvMetadata(
        params (CompiledStageBindings Bindings, DxbcStageInfo Info)[] stages)
    {
        var map = new Dictionary<string, SharedSrvMetadata>(StringComparer.Ordinal);
        foreach (var (bindings, info) in stages)
        {
            var nameBySlot = new Dictionary<int, string>();
            foreach (var b in bindings.Buffers)
                nameBySlot[b.Slot] = b.Name;

            foreach (var (slot, srv) in info.Reflection.Srvs)
            {
                var hasRdef = !string.IsNullOrEmpty(srv.ReflectedName);
                var fields = srv.StructFields is { Count: > 0 } ? srv.StructFields : null;
                var typedComp = hasRdef && srv.InputType == ShaderInputType.Texture && srv.Dimension == ShaderResourceViewDimension.Buffer
                    ? Math.Clamp(srv.ComponentCount, 1, 4)
                    : (int?)null;

                if (fields is null && typedComp is null)
                    continue;

                var logicalName = nameBySlot.TryGetValue(slot, out var n)
                    ? n
                    : hasRdef ? srv.ReflectedName : $"t{slot}";

                if (map.TryGetValue(logicalName, out var existing))
                {
                    map[logicalName] = new SharedSrvMetadata(
                        existing.StructFields ?? fields,
                        existing.ComponentCount ?? typedComp);
                }
                else
                {
                    map[logicalName] = new SharedSrvMetadata(fields, typedComp);
                }
            }
        }

        return map;
    }

    public static SyntheticBufferSrvEntry ResolveBufferSrv(
        SyntheticBuffers buffers,
        int slot,
        ReflectedSrvBinding srvRefl,
        IReadOnlyDictionary<int, string> bufferNameBySlot,
        IReadOnlyDictionary<string, SharedSrvMetadata> sharedSrvMeta,
        int frameIdx)
    {
        var logicalName = bufferNameBySlot.TryGetValue(slot, out var contractName)
            ? contractName
            : !string.IsNullOrEmpty(srvRefl.ReflectedName)
                ? srvRefl.ReflectedName
                : $"t{slot}";

        sharedSrvMeta.TryGetValue(logicalName, out var sharedMeta);
        var effectiveSrv = sharedMeta?.ComponentCount is { } cc ? srvRefl with { ComponentCount = cc } : srvRefl;
        return buffers.GetOrCreateBufferSrv(logicalName, frameIdx, effectiveSrv, sharedMeta?.StructFields);
    }

    private static List<(string Name, bool IsSynthetic, ReflectedUavBinding Refl)> BuildNamedUavList(
        CompiledStageBindings bindings,
        StageReflectionInfo refl)
    {
        var bySlot = new Dictionary<int, string>();
        foreach (var u in bindings.Uavs)
        {
            if (!string.IsNullOrEmpty(u.Name))
                bySlot[u.Slot] = u.Name;
        }

        var list = new List<(string Name, bool IsSynthetic, ReflectedUavBinding Refl)>(refl.Uavs.Count);
        foreach (var (slot, uav) in refl.Uavs.OrderBy(kv => kv.Key))
        {
            if (bySlot.TryGetValue(slot, out var contractName))
                list.Add((contractName, false, uav));
            else if (!string.IsNullOrEmpty(uav.ReflectedName))
                list.Add((uav.ReflectedName, false, uav));
            else
                list.Add(($"u{slot}", true, uav));
        }

        return list;
    }

    private static bool TryValidatePair(
        string name,
        ReflectedUavBinding orig,
        ReflectedUavBinding candidate,
        out PairedUavSpec? spec,
        out string? error)
    {
        spec = null;
        error = null;

        if (orig.IsBuffer != candidate.IsBuffer)
        {
            error = $"UAV '{name}' resource kind mismatch: orig={orig.InputType}/{orig.Dimension}, new={candidate.InputType}/{candidate.Dimension}";
            return false;
        }

        if (orig.InputType != candidate.InputType)
        {
            error = $"UAV '{name}' type mismatch: orig={orig.InputType}, new={candidate.InputType}";
            return false;
        }

        if (!orig.IsBuffer && orig.Dimension != candidate.Dimension)
        {
            error = $"UAV '{name}' texture dimension mismatch: orig={orig.Dimension}, new={candidate.Dimension}";
            return false;
        }

        if (orig.InputType is ShaderInputType.UnorderedAccessViewRWStructured
            or ShaderInputType.UnorderedAccessViewAppendStructured
            or ShaderInputType.UnorderedAccessViewConsumeStructured
            or ShaderInputType.UnorderedAccessViewRWStructuredWithCounter &&
            orig.Stride != candidate.Stride)
        {
            error = $"UAV '{name}' structured stride mismatch: orig={orig.Stride}, new={candidate.Stride}";
            return false;
        }

        var effectiveCompCount = Math.Clamp(orig.ComponentCount, 1, 4);
        if (orig.InputType == ShaderInputType.UnorderedAccessViewRWTyped)
        {
            var origInt = orig.ReturnType is ResourceReturnType.UInt or ResourceReturnType.SInt;
            var newInt = candidate.ReturnType is ResourceReturnType.UInt or ResourceReturnType.SInt;
            if (origInt != newInt)
            {
                error = $"UAV '{name}' return type mismatch: orig={orig.ReturnType}, new={candidate.ReturnType}";
                return false;
            }

            var origHasRdef = !string.IsNullOrEmpty(orig.ReflectedName);
            var candHasRdef = !string.IsNullOrEmpty(candidate.ReflectedName);
            if (origHasRdef && candHasRdef && orig.ComponentCount != candidate.ComponentCount)
            {
                error = $"UAV '{name}' component count mismatch: orig={orig.ComponentCount}, new={candidate.ComponentCount}";
                return false;
            }

            effectiveCompCount = !origHasRdef && candHasRdef
                ? Math.Clamp(candidate.ComponentCount, 1, 4)
                : Math.Clamp(orig.ComponentCount, 1, 4);
        }

        var fields = candidate.StructFields is { Count: > 0 }
            ? candidate.StructFields
            : orig.StructFields;

        spec = new PairedUavSpec(name, orig.Slot, candidate.Slot, orig, candidate, fields, effectiveCompCount);
        return true;
    }
}
