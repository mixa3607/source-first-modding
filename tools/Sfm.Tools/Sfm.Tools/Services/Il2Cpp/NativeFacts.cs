using System.Text.Json.Serialization;
using JetBrains.Annotations;

namespace Sfm.Tools.Services.Il2Cpp;

[UsedImplicitly(ImplicitUseTargetFlags.WithMembers)]
public sealed record NativeExclusion(long Address, string Name, string Reason);

[UsedImplicitly(ImplicitUseTargetFlags.WithMembers)]
public sealed record NativeCoverage(int ExpectedMethods, int CheckedMethods, List<NativeExclusion> Exclusions);

[UsedImplicitly(ImplicitUseTargetFlags.WithMembers)]
[method: JsonConstructor]
public sealed record NativeFieldAccess(
    [property: JsonPropertyName("ownerType")] string? OwnerType,
    [property: JsonPropertyName("isArg0")] bool IsArg0,
    [property: JsonPropertyName("isStatic")] bool IsStatic,
    [property: JsonPropertyName("offset")] int Offset,
    [property: JsonPropertyName("size")] int Size,
    [property: JsonPropertyName("kind")] string? Kind,
    [property: JsonPropertyName("raw")] bool Raw,
    [property: JsonPropertyName("tainted")] bool Tainted = false,
    [property: JsonPropertyName("isZeroWrite")] bool IsZeroWrite = false);

[UsedImplicitly(ImplicitUseTargetFlags.WithMembers)]
[method: JsonConstructor]
public sealed record NativeFloatConst(
    [property: JsonPropertyName("value")] double Value,
    [property: JsonPropertyName("bits")] string? Bits,
    [property: JsonPropertyName("nbytes")] int NBytes,
    [property: JsonPropertyName("source")] string? Source);

[UsedImplicitly(ImplicitUseTargetFlags.WithMembers)]
[method: JsonConstructor]
public sealed record NativeFacts(int SchemaVersion, string? FullType, List<NativeFacts.Method?>? Methods)
{
    [UsedImplicitly(ImplicitUseTargetFlags.WithMembers)]
    [method: JsonConstructor]
    public sealed record Method(
        long Address,
        string? Name,
        long Size,
        List<string?>? Callees,
        List<string?>? Strings,
        string? Exclusion,
        string? Arg0Type = null,
        List<NativeFieldAccess?>? FieldAccesses = null,
        List<NativeFloatConst?>? FloatConstants = null,
        int CatchCount = 0);

    public static (List<NativeMethodFacts> Methods, NativeCoverage Coverage) Validate(
        NativeFacts? facts, string fullType, HashSet<long> expectedAddresses)
    {
        if (facts is null || facts.SchemaVersion is not (1 or 2) || facts.FullType != fullType ||
            facts.Methods is not { Count: > 0, })
        {
            throw new InvalidDataException($"Expected native facts for '{fullType}' (schema version 1 or 2).");
        }

        var addresses = new HashSet<long>();
        var methods = new List<NativeMethodFacts>();
        var exclusions = new List<NativeExclusion>();
        foreach (var method in facts.Methods)
        {
            if (method is null || method.Address <= 0 ||
                method.Size < 0 || string.IsNullOrEmpty(method.Name) ||
                method.Callees is null || method.Strings is null || !addresses.Add(method.Address))
            {
                throw new InvalidDataException("Native facts contain an invalid or repeated method.");
            }

            if (method.Exclusion is { } reason)
            {
                var validExclusion = (reason == "shared-small-function" && method.Size is > 0 and <= 32) ||
                                     (reason == "no-ida-function" && method.Size == 0);
                if (!validExclusion)
                    throw new InvalidDataException($"Invalid exclusion for native method '{method.Name}'.");

                exclusions.Add(new NativeExclusion(method.Address, method.Name, reason));
            }
            else
            {
                if (method.Size <= 0)
                    throw new InvalidDataException("Native facts contain an invalid or repeated method.");
                methods.Add(new NativeMethodFacts(
                    method.Address,
                    method.Name,
                    ReadEvidence(method.Callees),
                    ReadEvidence(method.Strings),
                    method.Arg0Type ?? "",
                    ReadFieldAccesses(method.FieldAccesses),
                    ReadFloatConstants(method.FloatConstants),
                    method.CatchCount));
            }
        }

        if (!expectedAddresses.SetEquals(addresses) || (methods.Count == 0 && exclusions.Count == 0))
            throw new InvalidDataException("Native facts do not cover this type's method addresses.");

        return (methods, new NativeCoverage(addresses.Count, methods.Count, exclusions));
    }

    public static HashSet<string> CollectObservedExceptions(
        IReadOnlyList<NativeMethodFacts>? nativeMethods,
        IReadOnlyList<ExtraMethodFacts>? extraTargetMethods = null)
    {
        var observed = new HashSet<string>(StringComparer.Ordinal);

        void Collect(IEnumerable<string> callees)
        {
            foreach (var callee in callees)
            {
                if (!Il2CppNameHelper.TryParseNativeMethodName(callee, out var typeSegment, out _))
                    continue;
                var dot = typeSegment.LastIndexOf('.');
                var simpleName = dot >= 0 ? typeSegment[(dot + 1)..] : typeSegment;
                if (simpleName.EndsWith("Exception", StringComparison.Ordinal))
                    observed.Add(simpleName);
            }
        }

        if (nativeMethods is not null)
        {
            foreach (var method in nativeMethods)
                Collect(method.Callees);
        }

        if (extraTargetMethods is not null)
        {
            foreach (var method in extraTargetMethods)
                Collect(method.Callees);
        }

        return observed;
    }

    internal static string[] ReadEvidence(List<string?> values) =>
        values.Select(value => value ?? throw new InvalidDataException("Native evidence contains a null entry."))
            .ToArray();

    internal static NativeFieldAccess[] ReadFieldAccesses(List<NativeFieldAccess?>? values)
    {
        if (values is null) return [];
        var list = new NativeFieldAccess[values.Count];
        for (var i = 0; i < values.Count; i++)
        {
            var item = values[i] ?? throw new InvalidDataException("Native field access contains a null entry.");
            if (item.Kind is not ("read" or "write" or "rw" or "ref"))
                throw new InvalidDataException($"Invalid native field access kind '{item.Kind}'.");
            list[i] = item;
        }

        return list;
    }

    internal static NativeFloatConst[] ReadFloatConstants(List<NativeFloatConst?>? values)
    {
        if (values is null) return [];
        var list = new NativeFloatConst[values.Count];
        for (var i = 0; i < values.Count; i++)
        {
            list[i] = values[i] ?? throw new InvalidDataException("Native float constant contains a null entry.");
        }

        return list;
    }
}

[UsedImplicitly(ImplicitUseTargetFlags.WithMembers)]
[method: JsonConstructor]
public sealed record ExtraNativeFacts(int SchemaVersion, List<ExtraNativeFacts.Method?>? Methods)
{
    [UsedImplicitly(ImplicitUseTargetFlags.WithMembers)]
    [method: JsonConstructor]
    public sealed record Method(
        long Address,
        string? Name,
        long Size,
        List<string?>? Callees,
        List<string?>? Strings,
        string? Arg0Type = null,
        List<NativeFieldAccess?>? FieldAccesses = null,
        List<NativeFloatConst?>? FloatConstants = null,
        int CatchCount = 0);

    public static List<ExtraMethodFacts> Validate(ExtraNativeFacts? facts)
    {
        if (facts is null || facts.SchemaVersion is not (1 or 2) || facts.Methods is null)
            throw new InvalidDataException("Expected extra native facts (schema version 1 or 2).");

        var methods = new List<ExtraMethodFacts>();
        foreach (var method in facts.Methods)
        {
            if (method is null || method.Address <= 0 ||
                method.Size < 0 || string.IsNullOrEmpty(method.Name) ||
                method.Callees is null || method.Strings is null)
            {
                throw new InvalidDataException("Extra native facts contain an invalid method.");
            }

            if (method.Size <= 0)
                continue;

            methods.Add(new ExtraMethodFacts(
                method.Address,
                method.Name,
                NativeFacts.ReadEvidence(method.Callees),
                NativeFacts.ReadEvidence(method.Strings),
                method.Arg0Type ?? "",
                NativeFacts.ReadFieldAccesses(method.FieldAccesses),
                NativeFacts.ReadFloatConstants(method.FloatConstants),
                method.CatchCount));
        }

        return methods;
    }
}

public sealed record NativeMethodFacts(
    long Address,
    string Name,
    string[] Callees,
    string[] Strings,
    string Arg0Type,
    NativeFieldAccess[] FieldAccesses,
    NativeFloatConst[] FloatConstants,
    int CatchCount = 0);

public sealed record ExtraMethodFacts(
    long Address,
    string Name,
    string[] Callees,
    string[] Strings,
    string Arg0Type,
    NativeFieldAccess[] FieldAccesses,
    NativeFloatConst[] FloatConstants,
    int CatchCount = 0);
