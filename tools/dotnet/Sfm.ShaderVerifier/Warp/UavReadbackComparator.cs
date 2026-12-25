using System.Buffers.Binary;
using System.Globalization;
using Sfm.Common.Models;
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
    IReadOnlyList<ReflectedBufferField>? EffectiveStructFields);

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

        if (orig.InputType == ShaderInputType.UnorderedAccessViewRWTyped)
        {
            var origInt = orig.ReturnType is ResourceReturnType.UInt or ResourceReturnType.SInt;
            var newInt = candidate.ReturnType is ResourceReturnType.UInt or ResourceReturnType.SInt;
            if (origInt != newInt)
            {
                error = $"UAV '{name}' return type mismatch: orig={orig.ReturnType}, new={candidate.ReturnType}";
                return false;
            }
        }

        var fields = candidate.StructFields is { Count: > 0 }
            ? candidate.StructFields
            : orig.StructFields;

        spec = new PairedUavSpec(name, orig.Slot, candidate.Slot, orig, candidate, fields);
        return true;
    }
}

internal sealed class UavComparisonAccumulator
{
    private readonly string _name;
    private readonly int _origSlot;
    private readonly int _newSlot;
    private readonly string _kind;
    private readonly ReflectedUavBinding _reflection;
    private readonly IReadOnlyList<ReflectedBufferField>? _structFields;
    private readonly uint _stride;
    private readonly uint _initialCount;
    private readonly bool _preferBitwiseRaw;

    private int _totalElements;
    private int _modifiedOrig;
    private int _modifiedNew;
    private int _bitwiseMismatches;
    private int _nanMismatches;
    private double _floatSumErr;
    private int _floatComparedLanes;
    private int _floatMatched1e3;
    private double _maxAbsErr;
    private uint? _lastCounterOrig;
    private uint? _lastCounterNew;
    private bool _counterMismatch;
    private string? _worstSample;

    public UavComparisonAccumulator(
        string name,
        int origSlot,
        int newSlot,
        string kind,
        ReflectedUavBinding reflection,
        IReadOnlyList<ReflectedBufferField>? structFields,
        uint stride,
        uint initialCount,
        bool preferBitwiseRaw = false)
    {
        _name = name;
        _origSlot = origSlot;
        _newSlot = newSlot;
        _kind = kind;
        _reflection = reflection;
        _structFields = structFields;
        _stride = stride;
        _initialCount = initialCount;
        _preferBitwiseRaw = preferBitwiseRaw;
    }

    public static List<UavComparisonAccumulator> CreateAll(
        List<PairedUavSpec> pairs,
        bool preferBitwiseRaw = false)
    {
        var list = new List<UavComparisonAccumulator>(pairs.Count);
        foreach (var p in pairs)
        {
            var kind = ResolveKindName(p.OrigReflection);
            var stride = p.OrigReflection.IsBuffer
                ? Math.Max(4u, p.OrigReflection.Stride)
                : (uint)((p.OrigReflection.ComponentCount == 3 ? 4 : Math.Clamp(p.OrigReflection.ComponentCount, 1, 4)) * 4);
            var initCount = p.OrigReflection.InputType switch
            {
                ShaderInputType.UnorderedAccessViewAppendStructured => 0u,
                ShaderInputType.UnorderedAccessViewConsumeStructured => (uint)(SyntheticBuffers.DefaultBufferElements / 2),
                ShaderInputType.UnorderedAccessViewRWStructuredWithCounter => 16u,
                _ => SyntheticBuffers.KeepCounterSentinel,
            };
            list.Add(new UavComparisonAccumulator(
                p.LogicalName,
                p.OrigSlot,
                p.NewSlot,
                kind,
                p.OrigReflection,
                p.EffectiveStructFields,
                stride,
                initCount,
                preferBitwiseRaw));
        }

        return list;
    }

    public static string ResolveKindName(ReflectedUavBinding refl) =>
        refl.InputType switch
        {
            ShaderInputType.UnorderedAccessViewAppendStructured => "AppendStructuredBuffer",
            ShaderInputType.UnorderedAccessViewConsumeStructured => "ConsumeStructuredBuffer",
            ShaderInputType.UnorderedAccessViewRWStructuredWithCounter => "RWStructuredBufferWithCounter",
            ShaderInputType.UnorderedAccessViewRWStructured => "RWStructuredBuffer",
            ShaderInputType.UnorderedAccessViewRWByteAddress => "RWByteAddressBuffer",
            _ => refl.Dimension switch
            {
                ShaderResourceViewDimension.Buffer => "RWBuffer",
                ShaderResourceViewDimension.Texture1D => "RWTexture1D",
                ShaderResourceViewDimension.Texture1DArray => "RWTexture1DArray",
                ShaderResourceViewDimension.Texture2DArray => "RWTexture2DArray",
                ShaderResourceViewDimension.Texture3D => "RWTexture3D",
                _ => "RWTexture2D",
            },
        };

    public void Accumulate(
        byte[] seedBytes,
        byte[] origBytes,
        byte[] newBytes,
        uint? counterOrig,
        uint? counterNew)
    {
        if (counterOrig is not null || counterNew is not null)
        {
            _lastCounterOrig = counterOrig;
            _lastCounterNew = counterNew;
            if (counterOrig != counterNew)
            {
                _counterMismatch = true;
                _worstSample ??= string.Format(
                    CultureInfo.InvariantCulture,
                    "counter mismatch orig={0} new={1}",
                    counterOrig,
                    counterNew);
            }
        }

        switch (_reflection.InputType)
        {
            case ShaderInputType.UnorderedAccessViewAppendStructured:
                CompareAppendBuffer(origBytes, newBytes, counterOrig ?? 0u, counterNew ?? 0u);
                break;

            case ShaderInputType.UnorderedAccessViewConsumeStructured:
                CompareConsumeBuffer(counterOrig ?? 0u, counterNew ?? 0u);
                break;

            case ShaderInputType.UnorderedAccessViewRWByteAddress:
                CompareRawWords(seedBytes, origBytes, newBytes);
                break;

            case ShaderInputType.UnorderedAccessViewRWStructured:
            case ShaderInputType.UnorderedAccessViewRWStructuredWithCounter:
                CompareStructuredBuffer(seedBytes, origBytes, newBytes);
                break;

            default:
                CompareTypedResource(seedBytes, origBytes, newBytes);
                break;
        }
    }

    public ComputeUavDiffReport FinalizeReport()
    {
        var mae = _floatComparedLanes > 0 ? _floatSumErr / _floatComparedLanes : 0.0;
        var matchRatio = _floatComparedLanes > 0
            ? (double)_floatMatched1e3 / _floatComparedLanes
            : _bitwiseMismatches == 0 && !_counterMismatch ? 1.0 : 0.0;

        var floatOk = _floatComparedLanes == 0 ||
                      (_nanMismatches == 0 && mae < 1e-3 && _maxAbsErr < 1e-2 && matchRatio >= 0.995);
        var ok = !_counterMismatch && _bitwiseMismatches == 0 && _nanMismatches == 0 && floatOk;

        return new ComputeUavDiffReport
        {
            Name = _name,
            OrigSlot = _origSlot,
            NewSlot = _newSlot,
            Kind = _kind,
            Ok = ok,
            TotalElements = _totalElements,
            ModifiedOrig = _modifiedOrig,
            ModifiedNew = _modifiedNew,
            BitwiseMismatches = _bitwiseMismatches,
            NanMismatches = _nanMismatches,
            Mae = Math.Round(mae, 7),
            MaxAbsErr = Math.Round(_maxAbsErr, 7),
            MatchRatio1e3 = Math.Round(matchRatio, 5),
            CounterOrig = _lastCounterOrig,
            CounterNew = _lastCounterNew,
            WorstSample = ok ? null : _worstSample,
        };
    }

    private void CompareConsumeBuffer(uint counterOrig, uint counterNew)
    {
        var elemCount = _stride > 0 ? (int)_initialCount : 0;
        _totalElements += elemCount;
        _modifiedOrig += (int)Math.Abs((long)_initialCount - counterOrig);
        _modifiedNew += (int)Math.Abs((long)_initialCount - counterNew);
    }

    private void CompareAppendBuffer(byte[] origBytes, byte[] newBytes, uint counterOrig, uint counterNew)
    {
        var stride = Math.Max(4, (int)_stride);
        var capacity = Math.Min(origBytes.Length, newBytes.Length) / stride;
        var countOrig = (int)Math.Min(counterOrig, (uint)capacity);
        var countNew = (int)Math.Min(counterNew, (uint)capacity);
        _totalElements += Math.Max(countOrig, countNew);
        _modifiedOrig += countOrig;
        _modifiedNew += countNew;

        if (countOrig != countNew)
        {
            _counterMismatch = true;
            return;
        }

        if (countOrig == 0)
            return;

        var origElems = ExtractSortedElements(origBytes, countOrig, stride);
        var newElems = ExtractSortedElements(newBytes, countNew, stride);

        for (var i = 0; i < countOrig; i++)
        {
            CompareStructElement(origElems[i], newElems[i], elemIndex: i, stride);
        }
    }

    private byte[][] ExtractSortedElements(byte[] bytes, int count, int stride)
    {
        var items = new byte[count][];
        for (var i = 0; i < count; i++)
        {
            var elem = new byte[stride];
            Buffer.BlockCopy(bytes, i * stride, elem, 0, stride);
            items[i] = elem;
        }

        Array.Sort(items, (a, b) => CompareElementSortKeys(a, b, stride));
        return items;
    }

    private int CompareElementSortKeys(byte[] a, byte[] b, int stride)
    {
        if (_structFields is { Count: > 0 })
        {
            foreach (var field in _structFields)
            {
                var dwords = field.Size / 4;
                for (var d = 0; d < dwords; d++)
                {
                    var off = field.Offset + (d * 4);
                    if (off + 4 > stride)
                        break;
                    var cmp = CompareWordSortKey(a, b, off, field.Type);
                    if (cmp != 0)
                        return cmp;
                }
            }

            return 0;
        }

        for (var off = 0; off + 4 <= stride; off += 4)
        {
            var cmp = CompareWordSortKey(a, b, off, ShaderVariableType.Float);
            if (cmp != 0)
                return cmp;
        }

        return 0;
    }

    private static int CompareWordSortKey(byte[] a, byte[] b, int off, ShaderVariableType type)
    {
        var ua = BinaryPrimitives.ReadUInt32LittleEndian(a.AsSpan(off, 4));
        var ub = BinaryPrimitives.ReadUInt32LittleEndian(b.AsSpan(off, 4));
        if (type is ShaderVariableType.Int or ShaderVariableType.UInt or ShaderVariableType.Bool)
            return ua.CompareTo(ub);

        var fa = BitConverter.UInt32BitsToSingle(ua);
        var fb = BitConverter.UInt32BitsToSingle(ub);
        if (IsNormalOrZeroFloat(ua) && IsNormalOrZeroFloat(ub))
        {
            var qa = Math.Round(fa * 1000.0);
            var qb = Math.Round(fb * 1000.0);
            return qa.CompareTo(qb);
        }

        return ua.CompareTo(ub);
    }

    private void CompareStructuredBuffer(byte[] seedBytes, byte[] origBytes, byte[] newBytes)
    {
        var stride = Math.Max(4, (int)_stride);
        var elemCount = Math.Min(seedBytes.Length, Math.Min(origBytes.Length, newBytes.Length)) / stride;
        _totalElements += elemCount;

        for (var e = 0; e < elemCount; e++)
        {
            var off = e * stride;
            var seedSpan = seedBytes.AsSpan(off, stride);
            var origSpan = origBytes.AsSpan(off, stride);
            var newSpan = newBytes.AsSpan(off, stride);

            if (!origSpan.SequenceEqual(seedSpan))
                _modifiedOrig++;
            if (!newSpan.SequenceEqual(seedSpan))
                _modifiedNew++;

            CompareStructElement(origSpan, newSpan, e, stride);
        }
    }

    private void CompareStructElement(ReadOnlySpan<byte> origSpan, ReadOnlySpan<byte> newSpan, int elemIndex, int stride)
    {
        if (_structFields is { Count: > 0 })
        {
            foreach (var field in _structFields)
            {
                var dwords = field.Size / 4;
                for (var d = 0; d < dwords; d++)
                {
                    var off = field.Offset + (d * 4);
                    if (off + 4 > stride)
                        break;

                    var ua = BinaryPrimitives.ReadUInt32LittleEndian(origSpan.Slice(off, 4));
                    var ub = BinaryPrimitives.ReadUInt32LittleEndian(newSpan.Slice(off, 4));
                    if (field.Type is ShaderVariableType.Int or ShaderVariableType.UInt or ShaderVariableType.Bool)
                        CompareBitwiseWord(ua, ub, elemIndex, off);
                    else
                        CompareFloatWord(ua, ub, elemIndex, off);
                }
            }

            return;
        }

        for (var off = 0; off + 4 <= stride; off += 4)
        {
            var ua = BinaryPrimitives.ReadUInt32LittleEndian(origSpan.Slice(off, 4));
            var ub = BinaryPrimitives.ReadUInt32LittleEndian(newSpan.Slice(off, 4));
            if (_preferBitwiseRaw)
                CompareBitwiseWord(ua, ub, elemIndex, off);
            else
                CompareHybridWord(ua, ub, elemIndex, off);
        }
    }

    private void CompareRawWords(byte[] seedBytes, byte[] origBytes, byte[] newBytes)
    {
        var words = Math.Min(seedBytes.Length, Math.Min(origBytes.Length, newBytes.Length)) / 4;
        _totalElements += words;

        for (var w = 0; w < words; w++)
        {
            var off = w * 4;
            var us = BinaryPrimitives.ReadUInt32LittleEndian(seedBytes.AsSpan(off, 4));
            var ua = BinaryPrimitives.ReadUInt32LittleEndian(origBytes.AsSpan(off, 4));
            var ub = BinaryPrimitives.ReadUInt32LittleEndian(newBytes.AsSpan(off, 4));
            if (ua != us)
                _modifiedOrig++;
            if (ub != us)
                _modifiedNew++;

            CompareHybridWord(ua, ub, elemIndex: w, byteOffset: off);
        }
    }

    private void CompareTypedResource(byte[] seedBytes, byte[] origBytes, byte[] newBytes)
    {
        var stride = Math.Max(4, (int)_stride);
        var comps = stride / 4;
        var elemCount = Math.Min(seedBytes.Length, Math.Min(origBytes.Length, newBytes.Length)) / stride;
        var isInteger = _reflection.ReturnType is ResourceReturnType.UInt or ResourceReturnType.SInt;
        _totalElements += elemCount;

        for (var e = 0; e < elemCount; e++)
        {
            var elemBase = e * stride;
            var seedSpan = seedBytes.AsSpan(elemBase, stride);
            var origSpan = origBytes.AsSpan(elemBase, stride);
            var newSpan = newBytes.AsSpan(elemBase, stride);

            if (!origSpan.SequenceEqual(seedSpan))
                _modifiedOrig++;
            if (!newSpan.SequenceEqual(seedSpan))
                _modifiedNew++;

            for (var c = 0; c < comps; c++)
            {
                var off = c * 4;
                var ua = BinaryPrimitives.ReadUInt32LittleEndian(origSpan.Slice(off, 4));
                var ub = BinaryPrimitives.ReadUInt32LittleEndian(newSpan.Slice(off, 4));
                if (isInteger)
                    CompareBitwiseWord(ua, ub, e, c);
                else
                    CompareFloatWord(ua, ub, e, c);
            }
        }
    }

    private void CompareBitwiseWord(uint ua, uint ub, int elemIndex, int lane)
    {
        if (ua == ub)
            return;

        _bitwiseMismatches++;
        _worstSample ??= string.Format(
            CultureInfo.InvariantCulture,
            "elem[{0}].lane{1} orig=0x{2:X8} ({3}) new=0x{4:X8} ({5})",
            elemIndex, lane, ua, unchecked((int)ua), ub, unchecked((int)ub));
    }

    private void CompareFloatWord(uint ua, uint ub, int elemIndex, int lane)
    {
        var a = BitConverter.UInt32BitsToSingle(ua);
        var b = BitConverter.UInt32BitsToSingle(ub);
        _floatComparedLanes++;

        if (IsNonFinite(a) || IsNonFinite(b))
        {
            if (SameNonFiniteKind(a, b))
            {
                _floatMatched1e3++;
                return;
            }

            _nanMismatches++;
            _worstSample ??= string.Format(
                CultureInfo.InvariantCulture,
                "elem[{0}].lane{1} orig={2} new={3}",
                elemIndex, lane, a, b);
            return;
        }

        var diff = Math.Abs((double)a - b);
        _floatSumErr += diff;
        if (diff <= 1e-3)
            _floatMatched1e3++;

        if (diff > _maxAbsErr)
        {
            _maxAbsErr = diff;
            if (diff > 1e-3)
            {
                _worstSample = string.Format(
                    CultureInfo.InvariantCulture,
                    "elem[{0}].lane{1} orig={2:F5} new={3:F5}",
                    elemIndex, lane, a, b);
            }
        }
    }

    private void CompareHybridWord(uint ua, uint ub, int elemIndex, int byteOffset)
    {
        if (ua == ub)
        {
            if (IsNormalOrZeroFloat(ua))
            {
                _floatComparedLanes++;
                _floatMatched1e3++;
            }

            return;
        }

        if (IsNormalOrZeroFloat(ua) && IsNormalOrZeroFloat(ub))
        {
            var a = BitConverter.UInt32BitsToSingle(ua);
            var b = BitConverter.UInt32BitsToSingle(ub);
            var absA = MathF.Abs(a);
            var absB = MathF.Abs(b);
            var inFloatRange = (absA == 0f || (absA >= 1e-6f && absA <= 1e6f)) &&
                               (absB == 0f || (absB >= 1e-6f && absB <= 1e6f));
            var diff = Math.Abs((double)a - b);
            if (inFloatRange && diff <= 1e-3)
            {
                _floatComparedLanes++;
                _floatSumErr += diff;
                _floatMatched1e3++;
                if (diff > _maxAbsErr)
                    _maxAbsErr = diff;
                return;
            }
        }

        CompareBitwiseWord(ua, ub, elemIndex, byteOffset);
    }

    private static bool IsNormalOrZeroFloat(uint bits)
    {
        var exp = (bits >> 23) & 0xFFu;
        return (exp != 0u && exp != 0xFFu) || (bits & 0x7FFFFFFFu) == 0u;
    }

    private static bool IsNonFinite(float v) => float.IsNaN(v) || float.IsInfinity(v);

    private static bool SameNonFiniteKind(float a, float b) =>
        (float.IsNaN(a) && float.IsNaN(b)) ||
        (float.IsPositiveInfinity(a) && float.IsPositiveInfinity(b)) ||
        (float.IsNegativeInfinity(a) && float.IsNegativeInfinity(b));
}
