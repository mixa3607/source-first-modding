using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

namespace Sfm.Tools.Commands.Reconstruction.Verification;

internal static class SemanticFactVerifier
{
    public static void Verify(
        Il2CppIndex index,
        string fullType,
        INamedTypeSymbol? targetSymbol,
        IReadOnlyList<NativeMethodFacts> methods,
        CSharpCompilation compilation,
        SyntaxTree syntaxTree,
        IReadOnlyList<ExtraMethodFacts>? extraCalleeFacts,
        HashSet<(string FullType, string MethodName, int ParamCount)> calledExternalMethods,
        List<string> mismatches,
        List<string> warnings,
        string assembly = "Assembly-CSharp",
        IReadOnlySet<string>? userAssemblies = null)
    {
        if (targetSymbol is null)
            return;

        var strippedTarget = TypeNameHelper.StripGenericArgs(fullType);
        var shadowedFullName = CandidateCompiler.GetShadowedFullName(fullType);

        if (!methods.Any(m => m.FieldAccesses.Length > 0 || m.FloatConstants.Length > 0 || m.CatchCount > 0))
        {
            // Still collect IOperation-level external calls (operators, delegate method groups, `: base(...)`)
            // so pass-2 extra-fact requests don't miss them when native methods carry only Calls/Strings.
            var model = compilation.GetSemanticModel(syntaxTree);
            CSharpFactExtractor.CollectFromNode(
                syntaxTree.GetRoot(),
                model,
                compilation,
                shadowedFullName,
                strippedTarget,
                new CSharpFactsBag(),
                calledExternalMethods);
            return;
        }

        var layout = new Il2CppFieldLayout(index, assembly);
        var bindingsByVa = layout.LoadMethodBindings(fullType);
        var baseClassVas = layout.LoadBaseMethodVas(targetSymbol, shadowedFullName, strippedTarget);

        var ctx = BuildContext(
            index, layout, targetSymbol, compilation, syntaxTree, extraCalleeFacts,
            calledExternalMethods, mismatches, warnings, assembly, userAssemblies,
            shadowedFullName, strippedTarget);

        foreach (var native in methods)
        {
            if (native.Address != 0 && baseClassVas.Contains(native.Address))
                continue;

            var methodBindings = bindingsByVa.TryGetValue(native.Address, out var blist) && blist.Count > 0
                ? blist
                : [ParseFallbackNativeName(native.Name, strippedTarget),];

            // Check every distinct binding on this VA (handles COMDAT-folded sibling methods in the same class).
            var seenBindings = new HashSet<(string Decl, string Method, int? ParamCount)>();
            foreach (var binding in methodBindings)
            {
                if (!seenBindings.Add((binding.DeclaringFullType, binding.MethodName, binding.ParamCount)))
                    continue;
                VerifyMethodBinding(ctx, native, binding);
            }

            // Check 2: Float constants (hard FAIL gate — class-wide, checked once per native method)
            VerifyFloatConstants(ctx, native);
        }
    }

    private static SemanticVerificationContext BuildContext(
        Il2CppIndex index,
        Il2CppFieldLayout layout,
        INamedTypeSymbol targetSymbol,
        CSharpCompilation compilation,
        SyntaxTree syntaxTree,
        IReadOnlyList<ExtraMethodFacts>? extraCalleeFacts,
        HashSet<(string FullType, string MethodName, int ParamCount)> calledExternalMethods,
        List<string> mismatches,
        List<string> warnings,
        string assembly,
        IReadOnlySet<string>? userAssemblies,
        string shadowedFullName,
        string strippedTarget)
    {
        var ownTypeTree = new Dictionary<string, INamedTypeSymbol>(StringComparer.Ordinal);
        CollectTypeTree(targetSymbol, shadowedFullName, strippedTarget, ownTypeTree);

        var ownMangledInst = new Dictionary<string, INamedTypeSymbol>(StringComparer.Ordinal);
        var ownMangledStatic = new Dictionary<string, INamedTypeSymbol>(StringComparer.Ordinal);
        foreach (var (tFull, sym) in ownTypeTree)
        {
            var mangled = Il2CppFieldLayout.MangleIl2CppName(tFull);
            ownMangledInst[mangled + "_o"] = sym;
            ownMangledInst[mangled + "_Fields"] = sym;
            ownMangledStatic[mangled + "_StaticFields"] = sym;
        }

        var baseUserTypes = new HashSet<string>(StringComparer.Ordinal);
        for (var bt = targetSymbol.BaseType; bt is not null && bt.SpecialType != SpecialType.System_Object; bt = bt.BaseType)
        {
            if (!IsTargetAssemblyOrCandidate(bt, assembly))
                break;
            var btFull = Il2CppFieldLayout.NormalizeTypeFull(bt, shadowedFullName, strippedTarget);
            baseUserTypes.Add(btFull);
            var mangled = Il2CppFieldLayout.MangleIl2CppName(btFull);
            ownMangledInst.TryAdd(mangled + "_o", bt);
            ownMangledInst.TryAdd(mangled + "_Fields", bt);
            ownMangledStatic.TryAdd(mangled + "_StaticFields", bt);

            foreach (var ctor in bt.InstanceConstructors)
                calledExternalMethods.Add((btFull, ".ctor", ctor.OriginalDefinition.Parameters.Length));
        }

        var autoPropGetters = new HashSet<(string TypeFull, string Name)>();
        var autoPropSetters = new HashSet<(string TypeFull, string Name)>();
        var events = new HashSet<(string TypeFull, string Name)>();
        foreach (var (tFull, sym) in ownTypeTree)
        {
            foreach (var prop in sym.GetMembers().OfType<IPropertySymbol>())
            {
                var hasBacking = sym.GetMembers().OfType<IFieldSymbol>()
                    .Any(f => f.IsImplicitlyDeclared && SymbolEqualityComparer.Default.Equals(f.AssociatedSymbol, prop));
                if (hasBacking)
                {
                    if (prop.GetMethod is not null) autoPropGetters.Add((tFull, prop.Name));
                    if (prop.SetMethod is not null) autoPropSetters.Add((tFull, prop.Name));
                }
            }

            foreach (var ev in sym.GetMembers().OfType<IEventSymbol>())
                events.Add((tFull, ev.Name));
        }

        var model = compilation.GetSemanticModel(syntaxTree);
        var root = syntaxTree.GetRoot();
        var classWideCs = new CSharpFactsBag();
        CSharpFactExtractor.CollectFromNode(
            root, model, compilation, shadowedFullName, strippedTarget, classWideCs, calledExternalMethods);

        var classWideInlined = new InlinedFactsBag();
        if (extraCalleeFacts is not null)
        {
            foreach (var extra in extraCalleeFacts)
                classWideInlined.AddFrom(extra, ownMangledInst);
        }

        return new SemanticVerificationContext
        {
            Index = index,
            Layout = layout,
            Compilation = compilation,
            SyntaxTree = syntaxTree,
            Model = model,
            Assembly = assembly,
            UserAssemblies = userAssemblies,
            ShadowedFullName = shadowedFullName,
            StrippedTarget = strippedTarget,
            OwnTypeTree = ownTypeTree,
            OwnMangledInst = ownMangledInst,
            OwnMangledStatic = ownMangledStatic,
            AutoPropGetters = autoPropGetters,
            AutoPropSetters = autoPropSetters,
            Events = events,
            BaseUserTypeFullNames = baseUserTypes,
            ClassWideCs = classWideCs,
            ClassWideInlined = classWideInlined,
            ExtraCalleeFacts = extraCalleeFacts,
            Mismatches = mismatches,
            Warnings = warnings,
        };
    }

    private static void VerifyMethodBinding(
        SemanticVerificationContext ctx,
        NativeMethodFacts native,
        NativeMethodBinding binding)
    {
        var isCompilerGenOwner = binding.DeclaringFullType.Contains('<') || binding.DeclaringFullType.Contains('>');
        var isCompilerGenMethod = binding.MethodName.Contains('<') || binding.MethodName.Contains('>');
        var declSym = !isCompilerGenOwner && ctx.OwnTypeTree.TryGetValue(binding.DeclaringFullType, out var ds) ? ds : null;

        CSharpFactsBag? perMethodCs = null;
        List<IMethodSymbol> matchedCsMethods = [];
        var canCheckPerMethod = !isCompilerGenOwner && !isCompilerGenMethod && declSym is not null;
        if (canCheckPerMethod)
        {
            perMethodCs = ctx.GetMethodWithInlining(declSym!, binding.MethodName, binding.ParamCount, out matchedCsMethods);
            if (perMethodCs is null)
                canCheckPerMethod = false;
        }

        var returnsHiddenStruct = matchedCsMethods.Any(m => Il2CppFieldLayout.IsStructReturnedByHiddenPtr(m.ReturnType)) ||
                                  (matchedCsMethods.Any(m => m.ReturnType.TypeKind == TypeKind.TypeParameter) &&
                                   IsForeignArg0Type(native.Arg0Type, declSym, ctx));
        var isStaticStructBuilder = binding.IsStatic && returnsHiddenStruct;
        var isCtor = binding.MethodName is ".ctor" or ".cctor";
        var inlined = ctx.GetInlinedFactsForMethod(canCheckPerMethod ? perMethodCs : null, isCtor);

        VerifyFieldAccesses(
            ctx, native, binding, declSym, isCompilerGenOwner, returnsHiddenStruct,
            isStaticStructBuilder, isCtor, canCheckPerMethod, perMethodCs, inlined);

        VerifyCatchParity(ctx, native, binding, canCheckPerMethod, perMethodCs, inlined);
    }

    private static void VerifyFieldAccesses(
        SemanticVerificationContext ctx,
        NativeMethodFacts native,
        NativeMethodBinding binding,
        INamedTypeSymbol? declSym,
        bool isCompilerGenOwner,
        bool returnsHiddenStruct,
        bool isStaticStructBuilder,
        bool isCtor,
        bool canCheckPerMethod,
        CSharpFactsBag? perMethodCs,
        InlinedFactsBag inlined)
    {
        foreach (var fa in native.FieldAccesses)
        {
            if (fa.Tainted || fa.Kind == "ref")
                continue;

            INamedTypeSymbol? ownerSym;
            var isClassInstance = false;

            if (fa.IsStatic)
            {
                if (string.IsNullOrEmpty(fa.OwnerType) || !ctx.OwnMangledStatic.TryGetValue(fa.OwnerType, out ownerSym))
                    continue;
            }
            else if (fa.IsArg0 && !binding.IsStatic)
            {
                if (isCompilerGenOwner || declSym is null || returnsHiddenStruct)
                    continue;
                ownerSym = declSym;
                isClassInstance = declSym.TypeKind == TypeKind.Class;
            }
            else
            {
                if (string.IsNullOrEmpty(fa.OwnerType))
                    continue;
                if (!ctx.OwnMangledInst.TryGetValue(fa.OwnerType, out ownerSym))
                {
                    VerifyOtherGameTypePackedWrite(ctx, native, binding, fa, canCheckPerMethod, perMethodCs, inlined);
                    continue;
                }

                if (isStaticStructBuilder && SymbolEqualityComparer.Default.Equals(ownerSym, declSym))
                    continue;
                isClassInstance = ownerSym.TypeKind == TypeKind.Class;
            }

            if (isClassInstance && fa.Offset < 0x10)
                continue; // Il2CppObject header (klass/monitor)

            var ownerFull = Il2CppFieldLayout.NormalizeTypeFull(ownerSym, ctx.ShadowedFullName, ctx.StrippedTarget);
            var fieldLayout = fa.IsStatic ? ctx.GetStaticLayout(ownerSym) : ctx.GetInstanceLayout(ownerSym);
            if (fieldLayout.Count == 0)
                continue;

            var hits = Il2CppFieldLayout.ResolveOverlappingFields(fieldLayout, fa.Offset, fa.Size);
            if (hits.Count == 0)
                continue;

            var isPacked = hits.Count > 1;
            var wantsWrite = fa.Kind is "write" or "rw";
            var wantsRead = fa.Kind is "read" or "rw";

            foreach (var field in hits)
            {
                if (field.IsCompilerGenerated || field.IsExternalInaccessible)
                    continue;
                if (field.Name == "m_CachedPtr" && field.DeclaringFullType == "UnityEngine.Object")
                    continue;
                if (field.Name == "m_CancellationTokenSource" && field.DeclaringFullType == "UnityEngine.MonoBehaviour")
                    continue;

                if (wantsWrite && field.CanWrite && !(isCtor && fa.IsZeroWrite && fa.Kind == "write"))
                {
                    CheckOwnFieldWrite(ctx, native, binding, fa, field, ownerFull, isPacked, canCheckPerMethod, perMethodCs, inlined);
                }

                if (wantsRead && field.CanRead && !isPacked && canCheckPerMethod)
                {
                    CheckOwnFieldRead(ctx, binding, fa, field, ownerFull, perMethodCs!, inlined);
                }
            }
        }
    }

    private static void VerifyOtherGameTypePackedWrite(
        SemanticVerificationContext ctx,
        NativeMethodFacts native,
        NativeMethodBinding binding,
        NativeFieldAccess fa,
        bool canCheckPerMethod,
        CSharpFactsBag? perMethodCs,
        InlinedFactsBag inlined)
    {
        if (fa.Kind is not ("write" or "rw") || fa.Size < 2 || string.IsNullOrEmpty(fa.OwnerType))
            return;

        if (ctx.ResolveOtherGameType(fa.OwnerType) is not { } otherSym)
            return;

        var otherLayout = ctx.GetInstanceLayout(otherSym);
        var otherHits = Il2CppFieldLayout.ResolveOverlappingFields(otherLayout, fa.Offset, fa.Size)
            .Where(f => !f.IsCompilerGenerated && !f.IsExternalInaccessible && f.CanWrite)
            .ToList();
        if (otherHits.Count <= 1)
            return;

        var otherFull = Il2CppFieldLayout.NormalizeTypeFull(otherSym, ctx.ShadowedFullName, ctx.StrippedTarget);
        var checkBag = canCheckPerMethod ? perMethodCs! : ctx.ClassWideCs;
        if (!otherHits.Any(f => HasField(checkBag.FieldWrites, otherFull, f)))
            return;

        foreach (var otherField in otherHits)
        {
            if (HasField(checkBag.FieldWrites, otherFull, otherField))
                continue;
            if (IsOtherFieldOffsetInlined(otherField, fa.OwnerType, inlined.OtherWriteOffsets))
                continue;

            var scopeKey = canCheckPerMethod
                ? $"other-packed:{binding.DeclaringFullType}.{binding.MethodName}:{otherFull}.{otherField.LogicalName}"
                : $"other-packed:class:{otherFull}.{otherField.LogicalName}";
            if (ctx.ReportedMismatches.Add(scopeKey))
            {
                ctx.Mismatches.Add(
                    $"Missing native packed {fa.Size}B field write to '{otherFull}.{otherField.LogicalName}' (+0x{otherField.Offset:X}, store at +0x{fa.Offset:X}) in '{binding.MethodName}' (observed in {native.Name}).");
            }
        }
    }

    private static void CheckOwnFieldWrite(
        SemanticVerificationContext ctx,
        NativeMethodFacts native,
        NativeMethodBinding binding,
        NativeFieldAccess fa,
        Il2CppFieldSlot field,
        string ownerFull,
        bool isPacked,
        bool canCheckPerMethod,
        CSharpFactsBag? perMethodCs,
        InlinedFactsBag inlined)
    {
        var satisfiedByAutoAccessor =
            (field.IsBackingField && binding.MethodName == $"set_{field.LogicalName}" &&
             (ctx.AutoPropSetters.Contains((ownerFull, field.LogicalName)) ||
              ctx.AutoPropSetters.Contains((field.DeclaringFullType, field.LogicalName)))) ||
            ((binding.MethodName == $"add_{field.LogicalName}" || binding.MethodName == $"remove_{field.LogicalName}") &&
             (ctx.Events.Contains((ownerFull, field.LogicalName)) ||
              ctx.Events.Contains((field.DeclaringFullType, field.LogicalName))));

        if (satisfiedByAutoAccessor || IsFieldOffsetInlined(field, fa, inlined.Arg0WriteOffsets, inlined.OwnWriteOffsets))
            return;

        var satisfiedClassWide = HasField(ctx.ClassWideCs.FieldWrites, ownerFull, field);
        var satisfiedPerMethod = !canCheckPerMethod || HasField(perMethodCs!.FieldWrites, ownerFull, field);

        if (satisfiedClassWide && satisfiedPerMethod)
            return;

        var scopeKey = canCheckPerMethod
            ? $"write:{binding.DeclaringFullType}.{binding.MethodName}:{field.DeclaringFullType}.{field.LogicalName}"
            : $"write:class:{field.DeclaringFullType}.{field.LogicalName}";
        if (ctx.ReportedMismatches.Add(scopeKey))
        {
            var packedNote = isPacked ? $", packed {fa.Size}B store at +0x{fa.Offset:X}" : "";
            var backingNote = field.IsBackingField ? " (auto-property backing field)" : "";
            ctx.Mismatches.Add(
                $"Missing native field write to '{ownerFull}.{field.LogicalName}' (+0x{field.Offset:X}{packedNote}){backingNote} in '{binding.MethodName}' (observed in {native.Name}).");
        }
    }

    private static void CheckOwnFieldRead(
        SemanticVerificationContext ctx,
        NativeMethodBinding binding,
        NativeFieldAccess fa,
        Il2CppFieldSlot field,
        string ownerFull,
        CSharpFactsBag perMethodCs,
        InlinedFactsBag inlined)
    {
        var satisfiedByAutoAccessor =
            (field.IsBackingField && binding.MethodName == $"get_{field.LogicalName}" &&
             (ctx.AutoPropGetters.Contains((ownerFull, field.LogicalName)) ||
              ctx.AutoPropGetters.Contains((field.DeclaringFullType, field.LogicalName)))) ||
            ((binding.MethodName == $"add_{field.LogicalName}" || binding.MethodName == $"remove_{field.LogicalName}") &&
             (ctx.Events.Contains((ownerFull, field.LogicalName)) ||
              ctx.Events.Contains((field.DeclaringFullType, field.LogicalName))));

        if (satisfiedByAutoAccessor ||
            HasField(perMethodCs.FieldReads, ownerFull, field) ||
            IsFieldOffsetInlined(field, fa, inlined.Arg0ReadOffsets, inlined.OwnReadOffsets))
        {
            return;
        }

        var warnKey = $"read:{binding.DeclaringFullType}.{binding.MethodName}:{field.DeclaringFullType}.{field.LogicalName}";
        if (ctx.ReportedWarnings.Add(warnKey))
        {
            ctx.Warnings.Add(
                $"Native field read of '{ownerFull}.{field.LogicalName}' (+0x{field.Offset:X}) not observed in C# method '{binding.MethodName}' (verify no wrong sibling field or dropped branch).");
        }
    }

    private static void VerifyFloatConstants(SemanticVerificationContext ctx, NativeMethodFacts native)
    {
        foreach (var fc in native.FloatConstants)
        {
            if (IsTrivialOrNoiseFloat(fc.Value))
                continue;

            if (!MatchesFloat(fc.Value, fc.NBytes, ctx.ClassWideCs, ctx.ClassWideInlined.FloatValues))
            {
                var key = $"float:{fc.Bits}:{fc.NBytes}";
                if (ctx.ReportedMismatches.Add(key))
                {
                    ctx.Mismatches.Add(
                        $"Missing native float constant {fc.Value:G9} ({fc.Bits}, {fc.NBytes}B) (observed in {native.Name}).");
                }
            }
        }
    }

    private static void VerifyCatchParity(
        SemanticVerificationContext ctx,
        NativeMethodFacts native,
        NativeMethodBinding binding,
        bool canCheckPerMethod,
        CSharpFactsBag? perMethodCs,
        InlinedFactsBag inlined)
    {
        if (native.CatchCount <= 0 || inlined.HasCatch)
            return;

        var hasCatch = canCheckPerMethod
            ? perMethodCs!.CatchCount > 0
            : ctx.ClassWideCs.CatchCount > 0;
        if (hasCatch)
            return;

        var key = canCheckPerMethod
            ? $"catch:{binding.DeclaringFullType}.{binding.MethodName}"
            : $"catch:closure:{native.Address}";
        if (ctx.ReportedMismatches.Add(key))
        {
            ctx.Mismatches.Add(
                $"Native method '{binding.MethodName}' has {native.CatchCount} C# catch handler(s) (observed in {native.Name}), but C# code has no try/catch block.");
        }
    }

    private static bool IsOtherFieldOffsetInlined(
        Il2CppFieldSlot field,
        string ownerMangled,
        HashSet<(string OwnerMangled, int Offset)> inlinedOtherWriteOffsets)
    {
        for (var off = field.Offset; off < field.EndOffset; off++)
        {
            if (inlinedOtherWriteOffsets.Contains((ownerMangled, off)))
                return true;
        }

        return false;
    }

    private static bool HasField(HashSet<(string TypeFull, string FieldLogical)> set, string ownerFull, Il2CppFieldSlot field) =>
        set.Contains((field.DeclaringFullType, field.LogicalName)) ||
        set.Contains((ownerFull, field.LogicalName));

    private static bool IsFieldOffsetInlined(
        Il2CppFieldSlot field,
        NativeFieldAccess fa,
        HashSet<int> arg0Offsets,
        HashSet<(bool IsStatic, string OwnerMangled, int Offset)> ownOffsets)
    {
        for (var off = field.Offset; off < field.EndOffset; off++)
        {
            if (fa.IsArg0 && !fa.IsStatic && arg0Offsets.Contains(off))
                return true;
            if (!string.IsNullOrEmpty(fa.OwnerType) && ownOffsets.Contains((fa.IsStatic, fa.OwnerType, off)))
                return true;
        }

        return false;
    }

    internal static bool IsTrivialOrNoiseFloat(double val)
    {
        if (!double.IsFinite(val)) return true;
        var abs = Math.Abs(val);
        if (abs.Equals(1.0)) return true;
        if (abs < 1e-12 || abs > 1e15) return true;
        return false;
    }

    internal static bool MatchesFloat(
        double val,
        int nbytes,
        CSharpFactsBag cs,
        List<(double Value, int NBytes)> inlinedFloats)
    {
        var absVal = Math.Abs(val);
        var tol = nbytes == 4 ? 1e-5 : 1e-10;

        foreach (var cv in cs.FloatValues)
        {
            if (AlmostEqual(val, cv, tol) || AlmostEqual(-val, cv, tol))
                return true;
            if (Math.Abs(cv) > 1e-9 && (AlmostEqual(val, 1.0 / cv, tol) || AlmostEqual(-val, 1.0 / cv, tol)))
                return true;
        }

        foreach (var (iv, _) in inlinedFloats)
        {
            if (AlmostEqual(val, iv, tol) || AlmostEqual(-val, iv, tol))
                return true;
        }

        if (Math.Abs(val - Math.Round(val)) < 1e-6 && absVal < 1e9)
        {
            var asLong = (long)Math.Round(val);
            if (cs.IntValues.Contains(asLong) || cs.IntValues.Contains(-asLong))
                return true;
        }

        if (absVal > 1e-9)
        {
            var recip = 1.0 / val;
            if (Math.Abs(recip - Math.Round(recip)) < 1e-4 && Math.Abs(recip) < 1e6)
            {
                var asLong = (long)Math.Round(recip);
                if (cs.IntValues.Contains(asLong) || cs.IntValues.Contains(-asLong))
                    return true;
            }
        }

        return false;
    }

    private static bool AlmostEqual(double a, double b, double relTol)
    {
        var diff = Math.Abs(a - b);
        var scale = Math.Max(Math.Abs(a), Math.Abs(b));
        return diff <= Math.Max(relTol * scale, 1e-7);
    }

    private static void CollectTypeTree(
        INamedTypeSymbol root,
        string shadowedFullName,
        string strippedTarget,
        Dictionary<string, INamedTypeSymbol> map)
    {
        var full = Il2CppFieldLayout.NormalizeTypeFull(root, shadowedFullName, strippedTarget);
        map[full] = root;
        foreach (var nested in root.GetTypeMembers())
            CollectTypeTree(nested, shadowedFullName, strippedTarget, map);
    }

    private static bool IsTargetAssemblyOrCandidate(INamedTypeSymbol type, string assembly)
    {
        var asm = type.ContainingAssembly?.Name;
        return string.Equals(asm, assembly, StringComparison.OrdinalIgnoreCase) ||
               string.Equals(asm, CandidateCompiler.CandidateAssemblyName, StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsForeignArg0Type(
        string? arg0Type,
        INamedTypeSymbol? declSym,
        SemanticVerificationContext ctx)
    {
        if (string.IsNullOrWhiteSpace(arg0Type) || declSym is null)
            return false;
        if (ctx.OwnMangledInst.ContainsKey(arg0Type))
            return false;

        var declFull = Il2CppFieldLayout.NormalizeTypeFull(declSym, ctx.ShadowedFullName, ctx.StrippedTarget);
        var declMangledPrefix = Il2CppFieldLayout.MangleIl2CppName(declFull) + "_";
        return !arg0Type.StartsWith(declMangledPrefix, StringComparison.Ordinal);
    }

    private static NativeMethodBinding ParseFallbackNativeName(string nativeName, string strippedTarget)
    {
        if (!TypeNameHelper.TryParseNativeMethodName(nativeName, out var decl, out var mName))
            return new NativeMethodBinding(strippedTarget, nativeName, false, null);

        return new NativeMethodBinding(decl, mName, mName == ".cctor", null);
    }
}
