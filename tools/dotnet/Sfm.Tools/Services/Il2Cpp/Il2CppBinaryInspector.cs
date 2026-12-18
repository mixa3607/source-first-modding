using System.Reflection.PortableExecutable;

namespace Sfm.Tools.Services.Il2Cpp;

public sealed record Il2CppMethodBinaryMetadata(
    Dictionary<string, long> MethodSizes,
    HashSet<string> PureNoopMethods,
    HashSet<long> NativeAddresses);

public static class Il2CppBinaryInspector
{
    public static Il2CppMethodBinaryMetadata LoadMethodMetadata(
        string gameAssemblyPath,
        Il2CppIndex index,
        string fullType,
        string assembly = "Assembly-CSharp")
    {
        var sizes = new Dictionary<string, long>(StringComparer.Ordinal);
        var allNoopCandidates = new Dictionary<string, bool>(StringComparer.Ordinal);
        var nativeAddresses = new HashSet<long>();

        var typeId = index.FindRequiredTypeId(fullType, assembly);

        using var gaStream = File.OpenRead(gameAssemblyPath);
        using var pe = new PEReader(gaStream);
        var peHeaders = pe.PEHeaders;

        foreach (var dm in index.GetDumpMethods(typeId, includeRanges: true))
        {
            if (dm.Va is { } va)
                nativeAddresses.Add(va);

            var parsed = Il2CppIndex.ParseDumpMethodDeclaration(dm.Declaration);
            if (parsed is null) continue;
            var key = $"{parsed.Value.Name}/{parsed.Value.ParamCount}";

            if (dm.RangeStartRva is { } startRva && dm.RangeEndRva is { } endRva)
            {
                var size = endRva - startRva;
                sizes[key] = sizes.TryGetValue(key, out var prev) ? Math.Min(prev, size) : size;
            }

            if (dm.Rva is { } rva && parsed.Value.Name is not (".ctor" or ".cctor"))
            {
                var isNoop = IsImmediateRetAtRva(gaStream, peHeaders, rva);
                allNoopCandidates[key] = allNoopCandidates.TryGetValue(key, out var prevNoop)
                    ? (prevNoop && isNoop)
                    : isNoop;
            }
            else
            {
                allNoopCandidates[key] = false;
            }
        }

        foreach (var nested in index.GetNestedTypes(typeId))
        {
            foreach (var va in index.GetDistinctMethodVas(nested.Id))
                nativeAddresses.Add(va);
        }

        if (nativeAddresses.Count == 0)
        {
            foreach (var (va, _) in index.GetOpenGenericScriptMethods(fullType))
                nativeAddresses.Add(va);
        }

        var pureNoops = allNoopCandidates.Where(kv => kv.Value).Select(kv => kv.Key).ToHashSet(StringComparer.Ordinal);
        return new Il2CppMethodBinaryMetadata(sizes, pureNoops, nativeAddresses);
    }

    private static bool IsImmediateRetAtRva(FileStream fs, PEHeaders headers, long rva)
    {
        if (rva <= 0 || rva > uint.MaxValue)
            return false;

        Span<byte> instruction = stackalloc byte[3];
        var read = GameAssemblyPeInspector.ReadRvaInto(fs, headers, (uint)rva, instruction);
        return instruction[..read] is [0xC3, ..,] or [0xF3, 0xC3, ..,] or [0xC2, 0x00, 0x00,];
    }
}
