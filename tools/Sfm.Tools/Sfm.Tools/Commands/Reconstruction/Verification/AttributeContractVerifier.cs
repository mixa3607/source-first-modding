using System.Collections.Concurrent;
using System.Globalization;
using System.Text;
using AsmResolver;
using AsmResolver.DotNet;
using AsmResolver.DotNet.Signatures;
using Microsoft.CodeAnalysis;

namespace Sfm.Tools.Commands.Reconstruction.Verification;

internal static class AttributeContractVerifier
{
    private static readonly ConcurrentDictionary<(string Path, long LastWriteTicks), ModuleDefinition> ModuleCache = new();

    private static readonly HashSet<string> IgnoredAttributes = new(StringComparer.Ordinal)
    {
        "System.Runtime.CompilerServices.CompilerGeneratedAttribute",
        "System.Runtime.CompilerServices.IteratorStateMachineAttribute",
        "System.Runtime.CompilerServices.AsyncStateMachineAttribute",
        "System.Runtime.CompilerServices.AsyncIteratorStateMachineAttribute",
        "System.Runtime.CompilerServices.IsReadOnlyAttribute",
        "System.Runtime.CompilerServices.TupleElementNamesAttribute",
        "System.Runtime.CompilerServices.DynamicAttribute",
        "System.Runtime.CompilerServices.NullableAttribute",
        "System.Runtime.CompilerServices.NullableContextAttribute",
        "System.Runtime.CompilerServices.RefSafetyRulesAttribute",
        "System.Runtime.CompilerServices.ExtensionAttribute",
        "System.Diagnostics.DebuggerHiddenAttribute",
        "System.Diagnostics.DebuggerStepThroughAttribute",
        "System.Diagnostics.DebuggerBrowsableAttribute",
        "System.Diagnostics.DebuggableAttribute",
        "System.Reflection.DefaultMemberAttribute",
        "System.ParamArrayAttribute",
        "System.Runtime.InteropServices.OptionalAttribute",
        "System.Runtime.InteropServices.InAttribute",
        "System.Runtime.InteropServices.OutAttribute",
        "System.Runtime.InteropServices.StructLayoutAttribute",
        "System.Runtime.InteropServices.FieldOffsetAttribute",
        "System.Reflection.ObfuscationAttribute",
        "System.Reflection.ObfuscateAssemblyAttribute",
        "ConfusedByAttribute",
        "Sfm.ReconstructionAttribute",
    };

    public static HashSet<string> Verify(
        string repoRoot,
        string assembly,
        string fullType,
        INamedTypeSymbol candidateType,
        List<string> mismatches,
        string? cpp2ilOutputDir = null)
    {
        var serializedBackingProps = new HashSet<string>(StringComparer.Ordinal);
        var refDir = cpp2ilOutputDir ?? Path.Combine(repoRoot, "extracted", "cpp2il", "output");
        var dllPath = Path.Combine(refDir, $"{assembly}.dll");
        if (!File.Exists(dllPath))
            return serializedBackingProps;

        var module = LoadReferenceModule(dllPath);
        var metadataName = TypeNameHelper.ToMetadataName(fullType);
        var refType = FindType(module, metadataName);
        if (refType is null)
            return serializedBackingProps;

        VerifyTypeRecursive(refType, candidateType, mismatches, serializedBackingProps);
        return serializedBackingProps;
    }

    internal static ModuleDefinition LoadReferenceModule(string dllPath)
    {
        var fullPath = Path.GetFullPath(dllPath);
        var ticks = File.GetLastWriteTimeUtc(fullPath).Ticks;
        return ModuleCache.GetOrAdd((fullPath, ticks), static key => ModuleDefinition.FromFile(key.Path));
    }

    internal static TypeDefinition? FindType(ModuleDefinition module, string metadataName)
    {
        var parts = metadataName.Split('+');
        TypeDefinition? current = null;
        foreach (var top in module.TopLevelTypes)
        {
            var full = string.IsNullOrEmpty(top.Namespace) ? top.Name?.Value : $"{top.Namespace}.{top.Name}";
            if (string.Equals(full, parts[0], StringComparison.Ordinal))
            {
                current = top;
                break;
            }
        }

        if (current is null)
            return null;

        for (var i = 1; i < parts.Length; i++)
        {
            current = current.NestedTypes.FirstOrDefault(nt =>
                string.Equals(nt.Name?.Value, parts[i], StringComparison.Ordinal));
            if (current is null)
                return null;
        }

        return current;
    }

    private static void VerifyTypeRecursive(
        TypeDefinition refType,
        INamedTypeSymbol candType,
        List<string> mismatches,
        HashSet<string>? serializedBackingProps)
    {
        var typeLabel = $"Type '{candType.Name}'";

        // CLR Serializable flag on non-enum, non-delegate classes/structs
        if (refType.IsSerializable && candType.TypeKind is TypeKind.Class or TypeKind.Struct)
        {
            var hasSerializable = candType.GetAttributes().Any(a =>
                string.Equals(FormatRoslynType(a.AttributeClass), "System.SerializableAttribute", StringComparison.Ordinal));
            if (!hasSerializable)
                mismatches.Add($"{typeLabel} requires '[Serializable]' (from original metadata).");
        }

        VerifyCustomAttributes(refType.CustomAttributes, candType.GetAttributes(), typeLabel, targetPrefix: null, mismatches);

        // Fields & auto-property backing fields
        var candFields = candType.GetMembers()
            .OfType<IFieldSymbol>()
            .GroupBy(f => f.Name, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);
        var candProps = candType.GetMembers()
            .OfType<IPropertySymbol>()
            .GroupBy(p => p.Name, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.ToList(), StringComparer.Ordinal);

        foreach (var refField in refType.Fields)
        {
            var fname = refField.Name?.Value;
            if (string.IsNullOrEmpty(fname))
                continue;

            if (TypeNameHelper.TryExtractBackingPropertyName(fname, out var propName))
            {
                if (serializedBackingProps is not null &&
                    refField.CustomAttributes.Any(ca =>
                        string.Equals(ca.Constructor?.DeclaringType?.Name, "SerializeField", StringComparison.Ordinal)))
                {
                    serializedBackingProps.Add(propName);
                }

                if (!HasSignificantAttributes(refField.CustomAttributes) && !refField.IsNotSerialized)
                    continue;

                IFieldSymbol? candBacking = null;
                if (candFields.TryGetValue(fname, out var explicitField))
                {
                    candBacking = explicitField;
                }
                else if (candProps.TryGetValue(propName, out var props))
                {
                    foreach (var p in props)
                    {
                        candBacking = candType.GetMembers()
                            .OfType<IFieldSymbol>()
                            .FirstOrDefault(f => f.IsImplicitlyDeclared && SymbolEqualityComparer.Default.Equals(f.AssociatedSymbol, p));
                        if (candBacking is not null)
                            break;
                    }
                }

                if (candBacking is null)
                    continue;

                var label = $"Auto-property '{candType.Name}.{propName}' backing field";
                if (refField.IsNotSerialized && !HasNonSerialized(candBacking))
                    mismatches.Add($"{label} requires '[field: NonSerialized]' (from original metadata).");

                VerifyCustomAttributes(refField.CustomAttributes, candBacking.GetAttributes(), label, targetPrefix: "field: ", mismatches);
                continue;
            }

            if (IsCompilerGeneratedName(fname))
                continue;

            if (!candFields.TryGetValue(fname, out var candField))
                continue;

            var fieldLabel = $"Field '{candType.Name}.{fname}'";
            if (refField.IsNotSerialized && !HasNonSerialized(candField))
                mismatches.Add($"{fieldLabel} requires '[NonSerialized]' (from original metadata).");

            var skipRedundantSerializeField = candField.DeclaredAccessibility == Accessibility.Public;
            VerifyCustomAttributes(refField.CustomAttributes, candField.GetAttributes(), fieldLabel, targetPrefix: null,
                mismatches, skipSerializeField: skipRedundantSerializeField);
        }

        // Properties
        foreach (var refProp in refType.Properties)
        {
            var pname = refProp.Name?.Value;
            if (string.IsNullOrEmpty(pname) || IsCompilerGeneratedName(pname))
                continue;
            if (!HasSignificantAttributes(refProp.CustomAttributes))
                continue;

            var candProp = MatchProperty(candProps, refProp);
            if (candProp is null)
                continue;

            VerifyCustomAttributes(refProp.CustomAttributes, candProp.GetAttributes(),
                $"Property '{candType.Name}.{pname}'", targetPrefix: null, mismatches);
        }

        // Events
        var candEvents = candType.GetMembers()
            .OfType<IEventSymbol>()
            .GroupBy(e => e.Name, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);
        foreach (var refEvent in refType.Events)
        {
            var ename = refEvent.Name?.Value;
            if (string.IsNullOrEmpty(ename) || IsCompilerGeneratedName(ename))
                continue;
            if (!HasSignificantAttributes(refEvent.CustomAttributes))
                continue;

            if (!candEvents.TryGetValue(ename, out var candEvent))
                continue;

            VerifyCustomAttributes(refEvent.CustomAttributes, candEvent.GetAttributes(),
                $"Event '{candType.Name}.{ename}'", targetPrefix: null, mismatches);
        }

        // Methods & parameters
        var candMethods = candType.GetMembers().OfType<IMethodSymbol>().ToList();
        foreach (var refMethod in refType.Methods)
        {
            var mname = refMethod.Name?.Value;
            if (string.IsNullOrEmpty(mname) || IsCompilerGeneratedName(mname))
                continue;

            var needsMethodCheck = HasSignificantAttributes(refMethod.CustomAttributes)
                                   || HasExtensionAttribute(refMethod)
                                   || refMethod.ParameterDefinitions.Any(p =>
                                       HasSignificantAttributes(p.CustomAttributes) || HasParamArrayAttribute(p));
            if (!needsMethodCheck)
                continue;

            var candMethod = MatchMethod(candMethods, refMethod);
            if (candMethod is null)
                continue;

            var methodLabel = $"Method '{candType.Name}.{mname}'";
            if (HasExtensionAttribute(refMethod) && !candMethod.IsExtensionMethod)
                mismatches.Add($"{methodLabel} must be an extension method (first parameter requires 'this' modifier).");

            VerifyCustomAttributes(refMethod.CustomAttributes, candMethod.GetAttributes(), methodLabel, targetPrefix: null, mismatches);

            foreach (var refParam in refMethod.ParameterDefinitions)
            {
                if (refParam.Sequence <= 0)
                    continue;
                var paramIdx = refParam.Sequence - 1;
                if (paramIdx >= candMethod.Parameters.Length)
                    continue;

                var candParam = candMethod.Parameters[paramIdx];
                var paramLabel = $"Parameter '{candParam.Name}' of '{candType.Name}.{mname}'";
                if (HasParamArrayAttribute(refParam) && !candParam.IsParams)
                    mismatches.Add($"{paramLabel} requires 'params' modifier (from original metadata).");

                VerifyCustomAttributes(refParam.CustomAttributes, candParam.GetAttributes(), paramLabel, targetPrefix: null, mismatches);
            }
        }

        // Nested types (non-compiler-generated)
        var candNested = candType.GetTypeMembers()
            .GroupBy(t => t.MetadataName, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);
        foreach (var refNested in refType.NestedTypes)
        {
            var nname = refNested.Name?.Value;
            if (string.IsNullOrEmpty(nname) || IsCompilerGeneratedName(nname))
                continue;
            if (candNested.TryGetValue(nname, out var candNestedType))
                VerifyTypeRecursive(refNested, candNestedType, mismatches, serializedBackingProps: null);
        }
    }

    private static void VerifyCustomAttributes(
        IList<CustomAttribute> refAttributes,
        IReadOnlyList<AttributeData> candAttributes,
        string targetLabel,
        string? targetPrefix,
        List<string> mismatches,
        bool skipSerializeField = false)
    {
        var expected = new List<CanonicalAttribute>();
        foreach (var ca in refAttributes)
        {
            var attrType = ca.Constructor?.DeclaringType?.FullName;
            if (string.IsNullOrEmpty(attrType) || IgnoredAttributes.Contains(attrType))
                continue;
            if (skipSerializeField && string.Equals(attrType, "UnityEngine.SerializeField", StringComparison.Ordinal))
                continue;
            expected.Add(CanonicalizeReferenceAttribute(ca, attrType));
        }

        if (expected.Count == 0)
            return;

        var actual = new List<CanonicalAttribute>();
        foreach (var ad in candAttributes)
        {
            var attrType = FormatRoslynType(ad.AttributeClass);
            if (string.IsNullOrEmpty(attrType) || IgnoredAttributes.Contains(attrType))
                continue;
            actual.Add(CanonicalizeCandidateAttribute(ad, attrType));
        }

        // Match multiset of expected attributes against actual attributes
        var usedActual = new bool[actual.Count];
        foreach (var exp in expected)
        {
            var exactIdx = -1;
            for (var i = 0; i < actual.Count; i++)
            {
                if (!usedActual[i] && actual[i].Equals(exp))
                {
                    exactIdx = i;
                    break;
                }
            }

            if (exactIdx >= 0)
            {
                usedActual[exactIdx] = true;
                continue;
            }

            // Check if same attribute type exists with different arguments
            var sameTypeIdx = -1;
            for (var i = 0; i < actual.Count; i++)
            {
                if (!usedActual[i] && string.Equals(actual[i].TypeFullName, exp.TypeFullName, StringComparison.Ordinal))
                {
                    sameTypeIdx = i;
                    break;
                }
            }

            var prefix = targetPrefix ?? "";
            if (sameTypeIdx >= 0)
            {
                usedActual[sameTypeIdx] = true;
                mismatches.Add(
                    $"{targetLabel} has mismatched arguments on '[{prefix}{exp.FormatForDisplay()}]' " +
                    $"(got '[{prefix}{actual[sameTypeIdx].FormatForDisplay()}]').");
            }
            else
            {
                mismatches.Add($"{targetLabel} requires '[{prefix}{exp.FormatForDisplay()}]' (from original metadata).");
            }
        }
    }

    private static CanonicalAttribute CanonicalizeReferenceAttribute(CustomAttribute ca, string attrType)
    {
        var sig = ca.Signature;
        var ctorArgs = sig is null
            ? Array.Empty<string>()
            : sig.FixedArguments.Select(FormatAsmResolverArg).ToArray();
        var namedArgs = sig is null
            ? Array.Empty<string>()
            : sig.NamedArguments
                .Select(na => $"{na.MemberName}={FormatAsmResolverArg(na.Argument)}")
                .OrderBy(x => x, StringComparer.Ordinal)
                .ToArray();
        return new CanonicalAttribute(attrType, ctorArgs, namedArgs);
    }

    private static CanonicalAttribute CanonicalizeCandidateAttribute(AttributeData ad, string attrType)
    {
        var ctorArgs = ad.ConstructorArguments.Select(FormatRoslynArg).ToArray();
        var namedArgs = ad.NamedArguments
            .Select(na => $"{na.Key}={FormatRoslynArg(na.Value)}")
            .OrderBy(x => x, StringComparer.Ordinal)
            .ToArray();
        return new CanonicalAttribute(attrType, ctorArgs, namedArgs);
    }

    private static string FormatAsmResolverArg(CustomAttributeArgument arg)
    {
        if (arg.ArgumentType is SzArrayTypeSignature)
        {
            if (arg.IsNullArray)
                return "null";
            return "[" + string.Join(", ", arg.Elements.Select(FormatAsmResolverElement)) + "]";
        }

        return FormatAsmResolverElement(arg.Element);
    }

    private static string FormatAsmResolverElement(object? element)
    {
        if (element is BoxedArgument boxed)
            element = boxed.Value;

        return element switch
        {
            null => "null",
            bool b => b ? "true" : "false",
            char c => ((int)c).ToString(CultureInfo.InvariantCulture),
            sbyte v => v.ToString(CultureInfo.InvariantCulture),
            byte v => v.ToString(CultureInfo.InvariantCulture),
            short v => v.ToString(CultureInfo.InvariantCulture),
            ushort v => v.ToString(CultureInfo.InvariantCulture),
            int v => v.ToString(CultureInfo.InvariantCulture),
            uint v => v.ToString(CultureInfo.InvariantCulture),
            long v => v.ToString(CultureInfo.InvariantCulture),
            ulong v => v.ToString(CultureInfo.InvariantCulture),
            float f => f.ToString("R", CultureInfo.InvariantCulture),
            double d => d.ToString("R", CultureInfo.InvariantCulture),
            Utf8String s => QuoteString(s.Value),
            string s => QuoteString(s),
            TypeSignature ts => "typeof(" + FormatAsmResolverType(ts) + ")",
            _ => element.ToString() ?? "",
        };
    }

    private static string FormatRoslynArg(TypedConstant tc)
    {
        if (tc.IsNull)
            return "null";

        if (tc.Kind == TypedConstantKind.Array)
            return "[" + string.Join(", ", tc.Values.Select(FormatRoslynArg)) + "]";

        if (tc.Kind == TypedConstantKind.Type)
            return "typeof(" + FormatRoslynType(tc.Value as ITypeSymbol) + ")";

        return tc.Value switch
        {
            null => "null",
            bool b => b ? "true" : "false",
            char c => ((int)c).ToString(CultureInfo.InvariantCulture),
            sbyte v => v.ToString(CultureInfo.InvariantCulture),
            byte v => v.ToString(CultureInfo.InvariantCulture),
            short v => v.ToString(CultureInfo.InvariantCulture),
            ushort v => v.ToString(CultureInfo.InvariantCulture),
            int v => v.ToString(CultureInfo.InvariantCulture),
            uint v => v.ToString(CultureInfo.InvariantCulture),
            long v => v.ToString(CultureInfo.InvariantCulture),
            ulong v => v.ToString(CultureInfo.InvariantCulture),
            float f => f.ToString("R", CultureInfo.InvariantCulture),
            double d => d.ToString("R", CultureInfo.InvariantCulture),
            string s => QuoteString(s),
            _ => tc.Value.ToString() ?? "",
        };
    }

    private static string FormatAsmResolverType(TypeSignature? ts)
    {
        if (ts is null)
            return "";

        switch (ts)
        {
            case ByReferenceTypeSignature byRef:
                return FormatAsmResolverType(byRef.BaseType) + "&";
            case PointerTypeSignature ptr:
                return FormatAsmResolverType(ptr.BaseType) + "*";
            case GenericParameterSignature gp:
                return gp.ParameterType == GenericParameterType.Method ? $"!!{gp.Index}" : $"!{gp.Index}";
            case SzArrayTypeSignature sz:
                return FormatAsmResolverType(sz.BaseType) + "[]";
            case ArrayTypeSignature arr:
                return FormatAsmResolverType(arr.BaseType) + "[" + new string(',', Math.Max(0, arr.Rank - 1)) + "]";
            case GenericInstanceTypeSignature gi:
                var genBase = FormatAsmResolverTypeDefOrRef(gi.GenericType);
                var genArgs = string.Join(",", gi.TypeArguments.Select(FormatAsmResolverType));
                return $"{genBase}[{genArgs}]";
            case TypeDefOrRefSignature tdor:
                return FormatAsmResolverTypeDefOrRef(tdor.Type);
            case CorLibTypeSignature cor:
                return cor.FullName;
            default:
                return ts.FullName;
        }
    }

    private static string FormatAsmResolverTypeDefOrRef(ITypeDefOrRef? tdor)
    {
        if (tdor is null)
            return "";
        return tdor.FullName;
    }

    private static string FormatRoslynType(ITypeSymbol? symbol)
    {
        if (symbol is null)
            return "";

        if (symbol is IPointerTypeSymbol ptr)
            return FormatRoslynType(ptr.PointedAtType) + "*";

        if (symbol is ITypeParameterSymbol tp)
            return tp.TypeParameterKind == TypeParameterKind.Method ? $"!!{tp.Ordinal}" : $"!{tp.Ordinal}";

        if (symbol is IArrayTypeSymbol arr)
            return FormatRoslynType(arr.ElementType) + (arr.Rank == 1 ? "[]" : "[" + new string(',', arr.Rank - 1) + "]");

        if (symbol is INamedTypeSymbol named)
        {
            var stack = new Stack<string>();
            for (var cur = named; cur is not null; cur = cur.ContainingType)
                stack.Push(cur.MetadataName);
            var nested = string.Join('+', stack);
            var ns = named.ContainingNamespace is { IsGlobalNamespace: false, }
                ? named.ContainingNamespace.ToDisplayString()
                : "";
            var full = string.IsNullOrEmpty(ns) ? nested : $"{ns}.{nested}";
            if (named.IsGenericType && !named.IsUnboundGenericType && named.TypeArguments.Length > 0 &&
                !named.TypeArguments.All(t => t.TypeKind == TypeKind.TypeParameter))
            {
                var args = string.Join(",", named.TypeArguments.Select(FormatRoslynType));
                return $"{full}[{args}]";
            }

            return full;
        }

        return symbol.ToDisplayString();
    }

    private static string QuoteString(string s)
    {
        var sb = new StringBuilder(s.Length + 2);
        sb.Append('"');
        foreach (var ch in s)
        {
            switch (ch)
            {
                case '\\': sb.Append("\\\\"); break;
                case '"': sb.Append("\\\""); break;
                case '\r': sb.Append("\\r"); break;
                case '\n': sb.Append("\\n"); break;
                case '\t': sb.Append("\\t"); break;
                default: sb.Append(ch); break;
            }
        }

        sb.Append('"');
        return sb.ToString();
    }

    private static IMethodSymbol? MatchMethod(List<IMethodSymbol> candMethods, MethodDefinition refMethod)
    {
        var mname = refMethod.Name?.Value ?? "";
        var simpleRefName = mname.Contains('.') ? mname[(mname.LastIndexOf('.') + 1)..] : mname;
        var paramCount = refMethod.Parameters.Count;
        var candidates = candMethods.Where(m =>
            (string.Equals(m.Name, mname, StringComparison.Ordinal) ||
             (m.MethodKind == MethodKind.ExplicitInterfaceImplementation &&
              m.Name.EndsWith("." + simpleRefName, StringComparison.Ordinal))) &&
            m.Parameters.Length == paramCount).ToList();

        if (candidates.Count == 1)
            return candidates[0];
        if (candidates.Count == 0)
            return null;

        // Disambiguate overloads by parameter type names
        var refParamTypes = refMethod.Parameters.Select(p => NormalizeParamType(FormatAsmResolverType(p.ParameterType))).ToArray();
        foreach (var cand in candidates)
        {
            var ok = true;
            for (var i = 0; i < paramCount; i++)
            {
                var cType = NormalizeParamType(FormatRoslynType(cand.Parameters[i].Type));
                if (!string.Equals(cType, refParamTypes[i], StringComparison.Ordinal))
                {
                    ok = false;
                    break;
                }
            }

            if (ok)
                return cand;
        }

        return null;
    }

    private static IPropertySymbol? MatchProperty(Dictionary<string, List<IPropertySymbol>> candProps, PropertyDefinition refProp)
    {
        var pname = refProp.Name?.Value ?? "";
        var paramCount = refProp.Signature?.ParameterTypes.Count ?? 0;
        if (!candProps.TryGetValue(pname, out var list))
            return null;
        return list.FirstOrDefault(p => p.Parameters.Length == paramCount) ?? list.FirstOrDefault();
    }

    private static string NormalizeParamType(string t) =>
        t.EndsWith("&", StringComparison.Ordinal) ? t[..^1] : t;

    private static bool HasSignificantAttributes(IList<CustomAttribute> attrs) =>
        attrs.Any(ca =>
        {
            var full = ca.Constructor?.DeclaringType?.FullName;
            return !string.IsNullOrEmpty(full) && !IgnoredAttributes.Contains(full);
        });

    private static bool HasExtensionAttribute(MethodDefinition m) =>
        m.CustomAttributes.Any(ca =>
            string.Equals(ca.Constructor?.DeclaringType?.FullName,
                "System.Runtime.CompilerServices.ExtensionAttribute", StringComparison.Ordinal));

    private static bool HasParamArrayAttribute(ParameterDefinition p) =>
        p.CustomAttributes.Any(ca =>
            string.Equals(ca.Constructor?.DeclaringType?.FullName,
                "System.ParamArrayAttribute", StringComparison.Ordinal));

    private static bool HasNonSerialized(IFieldSymbol f) =>
        f.GetAttributes().Any(a =>
            string.Equals(FormatRoslynType(a.AttributeClass), "System.NonSerializedAttribute", StringComparison.Ordinal));

    private static bool IsCompilerGeneratedName(string name) =>
        name.Contains('<', StringComparison.Ordinal) ||
        name.Contains('>', StringComparison.Ordinal) ||
        name.StartsWith('$') ||
        name.StartsWith("_003C", StringComparison.Ordinal);

    private sealed record CanonicalAttribute(string TypeFullName, string[] CtorArgs, string[] NamedArgs)
    {
        public bool Equals(CanonicalAttribute? other)
        {
            if (other is null)
                return false;
            return string.Equals(TypeFullName, other.TypeFullName, StringComparison.Ordinal)
                   && CtorArgs.SequenceEqual(other.CtorArgs, StringComparer.Ordinal)
                   && NamedArgs.SequenceEqual(other.NamedArgs, StringComparer.Ordinal);
        }

        public override int GetHashCode() => HashCode.Combine(TypeFullName, CtorArgs.Length, NamedArgs.Length);

        public string FormatForDisplay()
        {
            var shortName = TypeFullName;
            var lastDot = shortName.LastIndexOf('.');
            if (lastDot >= 0)
                shortName = shortName[(lastDot + 1)..];
            if (shortName.EndsWith("Attribute", StringComparison.Ordinal) && shortName.Length > "Attribute".Length)
                shortName = shortName[..^"Attribute".Length];

            var allArgs = CtorArgs.Concat(NamedArgs).ToArray();
            return allArgs.Length == 0 ? shortName : $"{shortName}({string.Join(", ", allArgs)})";
        }
    }
}
