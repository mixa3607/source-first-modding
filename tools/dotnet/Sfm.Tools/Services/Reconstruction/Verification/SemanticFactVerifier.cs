using System.Text.Json;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Sfm.Tools.Services.Il2Cpp;
using Sfm.Tools.Services.Reconstruction.Analysis;
using Sfm.Tools.Services.Roslyn;

namespace Sfm.Tools.Services.Reconstruction.Verification;

internal sealed class SemanticFactVerifier
{
    public void Verify(
        Il2CppIndex index,
        string fullType,
        INamedTypeSymbol? targetSymbol,
        IReadOnlyList<NativeMethodFacts> methods,
        CSharpCompilation compilation,
        SyntaxTree syntaxTree,
        IReadOnlyList<NativeMethodFacts>? extraCalleeFacts,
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

        var layout = new Il2CppFieldLayout(index, assembly, CandidateCompiler.CandidateAssemblyName);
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
            CheckFloatConstants(
                native.FloatConstants.Select(fc => (fc.Value, fc.NBytes, fc.Bits)),
                ctx.ClassWideCs,
                ctx.ClassWideInlined.FloatValues,
                ctx.ReportedMismatches,
                evidenceKind: "native",
                methodLabel: native.Name,
                ctx.Mismatches);
        }
    }

    private static SemanticVerificationContext BuildContext(
        Il2CppIndex index,
        Il2CppFieldLayout layout,
        INamedTypeSymbol targetSymbol,
        CSharpCompilation compilation,
        SyntaxTree syntaxTree,
        IReadOnlyList<NativeMethodFacts>? extraCalleeFacts,
        HashSet<(string FullType, string MethodName, int ParamCount)> calledExternalMethods,
        List<string> mismatches,
        List<string> warnings,
        string assembly,
        IReadOnlySet<string>? userAssemblies,
        string shadowedFullName,
        string strippedTarget)
    {
        var ownTypeTree = new Dictionary<string, INamedTypeSymbol>(StringComparer.Ordinal);
        RoslynSymbolHelper.CollectTypeTree(targetSymbol, shadowedFullName, strippedTarget, ownTypeTree);

        var ownMangledInst = new Dictionary<string, INamedTypeSymbol>(StringComparer.Ordinal);
        var ownMangledStatic = new Dictionary<string, INamedTypeSymbol>(StringComparer.Ordinal);
        foreach (var (tFull, sym) in ownTypeTree)
        {
            var mangled = Il2CppNameHelper.MangleIl2CppName(tFull);
            ownMangledInst[mangled + "_o"] = sym;
            ownMangledInst[mangled + "_Fields"] = sym;
            ownMangledStatic[mangled + "_StaticFields"] = sym;
        }

        var baseUserTypes = new HashSet<string>(StringComparer.Ordinal);
        for (var bt = targetSymbol.BaseType; bt is not null && bt.SpecialType != SpecialType.System_Object; bt = bt.BaseType)
        {
            if (!IsTargetAssemblyOrCandidate(bt, assembly))
                break;
            var btFull = RoslynSymbolHelper.NormalizeShadowedTypeFull(bt, shadowedFullName, strippedTarget);
            baseUserTypes.Add(btFull);
            var mangled = Il2CppNameHelper.MangleIl2CppName(btFull);
            ownMangledInst.TryAdd(mangled + "_o", bt);
            ownMangledInst.TryAdd(mangled + "_Fields", bt);
            ownMangledStatic.TryAdd(mangled + "_StaticFields", bt);

            foreach (var ctor in bt.InstanceConstructors)
                calledExternalMethods.Add((btFull, ".ctor", ctor.OriginalDefinition.Parameters.Length));
        }

        var memberAccessors = OwnMemberAccessorIndex.Build(ownTypeTree);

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

        var methodFactsCache = new PerMethodCSharpFactsCache(
            compilation, syntaxTree, model, shadowedFullName, strippedTarget, includeUnityKnownConstants: true);

        return new SemanticVerificationContext
        {
            Index = index,
            Layout = layout,
            Compilation = compilation,
            Assembly = assembly,
            UserAssemblies = userAssemblies,
            ShadowedFullName = shadowedFullName,
            StrippedTarget = strippedTarget,
            OwnTypeTree = ownTypeTree,
            OwnMangledInst = ownMangledInst,
            OwnMangledStatic = ownMangledStatic,
            MemberAccessors = memberAccessors,
            MethodFactsCache = methodFactsCache,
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
        if (!isCompilerGenOwner && !isCompilerGenMethod && declSym is not null)
            perMethodCs = ctx.MethodFactsCache.GetMethodWithInlining(declSym, binding.MethodName, binding.ParamCount, out matchedCsMethods);

        var returnsHiddenStruct = matchedCsMethods.Any(m => Il2CppFieldLayout.IsStructReturnedByHiddenPtr(m.ReturnType)) ||
                                  (matchedCsMethods.Any(m => m.ReturnType.TypeKind == TypeKind.TypeParameter) &&
                                   IsForeignArg0Type(native.Arg0Type, declSym, ctx));
        var isStaticStructBuilder = binding.IsStatic && returnsHiddenStruct;
        var isCtor = binding.MethodName is ".ctor" or ".cctor";
        var inlined = ctx.GetInlinedFactsForMethod(perMethodCs, isCtor);

        VerifyFieldAccesses(
            ctx, native, binding, declSym, isCompilerGenOwner, returnsHiddenStruct,
            isStaticStructBuilder, isCtor, perMethodCs, inlined);

        CheckCatchParity(
            native.CatchCount,
            inlined.HasCatch,
            perMethodCs,
            ctx.ClassWideCs,
            binding.DeclaringFullType,
            binding.MethodName,
            fallbackKey: $"catch:closure:{native.Address}",
            evidenceKindCapitalized: "Native",
            observedSuffix: $" (observed in {native.Name})",
            ctx.ReportedMismatches,
            ctx.Mismatches);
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
                    VerifyOtherGameTypePackedWrite(ctx, native, binding, fa, perMethodCs, inlined);
                    continue;
                }

                if (isStaticStructBuilder && SymbolEqualityComparer.Default.Equals(ownerSym, declSym))
                    continue;
                isClassInstance = ownerSym.TypeKind == TypeKind.Class;
            }

            if (isClassInstance && fa.Offset < 0x10)
                continue; // Il2CppObject header (klass/monitor)

            var ownerFull = RoslynSymbolHelper.NormalizeShadowedTypeFull(ownerSym, ctx.ShadowedFullName, ctx.StrippedTarget);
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
                    var packedNote = isPacked ? $", packed {fa.Size}B store at +0x{fa.Offset:X}" : "";
                    CheckOwnFieldWrite(
                        ctx.MemberAccessors,
                        ctx.ClassWideCs,
                        perMethodCs,
                        binding.DeclaringFullType,
                        binding.MethodName,
                        ownerFull,
                        field.DeclaringFullType,
                        field.LogicalName,
                        field.IsBackingField,
                        IsFieldOffsetInlined(field, fa, inlined.Arg0WriteOffsets, inlined.OwnWriteOffsets),
                        evidenceKind: "native",
                        detailNote: $" (+0x{field.Offset:X}{packedNote})",
                        methodLabel: native.Name,
                        ctx.ReportedMismatches,
                        ctx.Mismatches);
                }

                if (wantsRead && field.CanRead && !isPacked && perMethodCs is not null)
                {
                    CheckOwnFieldRead(
                        ctx.MemberAccessors,
                        perMethodCs,
                        binding.DeclaringFullType,
                        binding.MethodName,
                        ownerFull,
                        field.DeclaringFullType,
                        field.LogicalName,
                        field.IsBackingField,
                        IsFieldOffsetInlined(field, fa, inlined.Arg0ReadOffsets, inlined.OwnReadOffsets),
                        evidenceKindCapitalized: "Native",
                        offsetNote: $" (+0x{field.Offset:X})",
                        ctx.ReportedWarnings,
                        ctx.Warnings);
                }
            }
        }
    }

    private static void VerifyOtherGameTypePackedWrite(
        SemanticVerificationContext ctx,
        NativeMethodFacts native,
        NativeMethodBinding binding,
        NativeFieldAccess fa,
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

        var otherFull = RoslynSymbolHelper.NormalizeShadowedTypeFull(otherSym, ctx.ShadowedFullName, ctx.StrippedTarget);
        var checkBag = perMethodCs ?? ctx.ClassWideCs;
        if (!otherHits.Any(f => HasField(checkBag.FieldWrites, otherFull, f.DeclaringFullType, f.LogicalName)))
            return;

        foreach (var otherField in otherHits)
        {
            if (HasField(checkBag.FieldWrites, otherFull, otherField.DeclaringFullType, otherField.LogicalName))
                continue;
            if (IsOtherFieldOffsetInlined(otherField, fa.OwnerType, inlined.OtherWriteOffsets))
                continue;

            var scopeKey = perMethodCs is not null
                ? $"other-packed:{binding.DeclaringFullType}.{binding.MethodName}:{otherFull}.{otherField.LogicalName}"
                : $"other-packed:class:{otherFull}.{otherField.LogicalName}";
            if (ctx.ReportedMismatches.Add(scopeKey))
            {
                ctx.Mismatches.Add(
                    $"Missing native packed {fa.Size}B field write to '{otherFull}.{otherField.LogicalName}' (+0x{otherField.Offset:X}, store at +0x{fa.Offset:X}) in '{binding.MethodName}' (observed in {native.Name}).");
            }
        }
    }

    internal static void CheckCallees(
        IEnumerable<NormalizedCallee> normalizedCallees,
        HashSet<string> checkedCallees,
        HashSet<string> referencedCallees,
        Func<NormalizedCallee, bool> isExempt,
        string evidenceKind,
        string methodLabel,
        List<string> mismatches)
    {
        foreach (var normalized in normalizedCallees)
        {
            if (!checkedCallees.Add(normalized.FullKey))
                continue;

            if (!referencedCallees.Contains(normalized.FullKey) &&
                !referencedCallees.Contains(normalized.ShortKey) &&
                !isExempt(normalized))
            {
                mismatches.Add($"Missing {evidenceKind} call '{normalized.FullKey}' (observed in {methodLabel}).");
            }
        }
    }

    internal static void CheckStrings(
        IEnumerable<string> strings,
        HashSet<string> checkedStrings,
        HashSet<string> stringLiterals,
        HashSet<string>? inlinedStrings,
        Func<string, bool>? shouldSkip,
        string evidenceKind,
        string methodLabel,
        List<string> mismatches)
    {
        foreach (var str in strings)
        {
            if (string.IsNullOrEmpty(str) || !checkedStrings.Add(str))
                continue;
            if (shouldSkip?.Invoke(str) == true)
                continue;

            if (!stringLiterals.Contains(str) && (inlinedStrings is null || !inlinedStrings.Contains(str)))
            {
                mismatches.Add(
                    $"Missing {evidenceKind} string literal {JsonSerializer.Serialize(str)} (observed in {methodLabel}).");
            }
        }
    }

    internal static void CheckFloatConstants(
        IEnumerable<(double Value, int NBytes, string? Bits)> floatConstants,
        CSharpFactsBag classWideCs,
        IReadOnlyList<(double Value, int NBytes)> inlinedFloats,
        HashSet<string> reportedMismatches,
        string evidenceKind,
        string methodLabel,
        List<string> mismatches)
    {
        foreach (var (value, nBytes, rawBits) in floatConstants)
        {
            if (FloatConstantMatcher.IsTrivialOrNoiseFloat(value))
                continue;

            if (!FloatConstantMatcher.MatchesFloat(value, nBytes, classWideCs, inlinedFloats))
            {
                var bits = rawBits ?? (nBytes == 4
                    ? $"0x{BitConverter.SingleToUInt32Bits((float)value):X8}"
                    : $"0x{BitConverter.DoubleToUInt64Bits(value):X16}");
                var key = $"float:{bits}:{nBytes}";
                if (reportedMismatches.Add(key))
                {
                    mismatches.Add(
                        $"Missing {evidenceKind} float constant {value:G9} ({bits}, {nBytes}B) (observed in {methodLabel}).");
                }
            }
        }
    }

    internal static void CheckCatchParity(
        int catchCount,
        bool inlinedHasCatch,
        CSharpFactsBag? perMethodCs,
        CSharpFactsBag classWideCs,
        string declaringFullType,
        string methodName,
        string fallbackKey,
        string evidenceKindCapitalized,
        string? observedSuffix,
        HashSet<string> reportedMismatches,
        List<string> mismatches)
    {
        if (catchCount <= 0 || inlinedHasCatch)
            return;

        var hasCatch = perMethodCs is not null ? perMethodCs.CatchCount > 0 : classWideCs.CatchCount > 0;
        if (hasCatch)
            return;

        var key = perMethodCs is not null
            ? $"catch:{declaringFullType}.{methodName}"
            : fallbackKey;
        if (reportedMismatches.Add(key))
        {
            mismatches.Add(
                $"{evidenceKindCapitalized} method '{methodName}' has {catchCount} catch handler(s){observedSuffix}, but C# code has no try/catch block.");
        }
    }

    internal static void CheckOwnFieldWrite(
        OwnMemberAccessorIndex memberAccessors,
        CSharpFactsBag classWideCs,
        CSharpFactsBag? perMethodCs,
        string methodDeclaringFullType,
        string methodName,
        string fieldOwnerFull,
        string fieldDeclaringFullType,
        string logicalName,
        bool isBackingField,
        bool isInlined,
        string evidenceKind,
        string? detailNote,
        string methodLabel,
        HashSet<string> reportedMismatches,
        List<string> mismatches)
    {
        if (isInlined ||
            memberAccessors.IsWriteSatisfiedByAutoAccessor(methodName, logicalName, isBackingField, fieldOwnerFull, fieldDeclaringFullType))
        {
            return;
        }

        var satisfied = HasField(classWideCs.FieldWrites, fieldOwnerFull, fieldDeclaringFullType, logicalName) &&
                        (perMethodCs is null || HasField(perMethodCs.FieldWrites, fieldOwnerFull, fieldDeclaringFullType, logicalName));
        if (satisfied)
            return;

        var scopeKey = perMethodCs is not null
            ? $"write:{methodDeclaringFullType}.{methodName}:{fieldDeclaringFullType}.{logicalName}"
            : $"write:class:{fieldDeclaringFullType}.{logicalName}";
        if (reportedMismatches.Add(scopeKey))
        {
            var backingNote = isBackingField ? " (auto-property backing field)" : "";
            mismatches.Add(
                $"Missing {evidenceKind} field write to '{fieldOwnerFull}.{logicalName}'{detailNote}{backingNote} in '{methodName}' (observed in {methodLabel}).");
        }
    }

    internal static void CheckOwnFieldRead(
        OwnMemberAccessorIndex memberAccessors,
        CSharpFactsBag perMethodCs,
        string methodDeclaringFullType,
        string methodName,
        string fieldOwnerFull,
        string fieldDeclaringFullType,
        string logicalName,
        bool isBackingField,
        bool isInlined,
        string evidenceKindCapitalized,
        string? offsetNote,
        HashSet<string> reportedWarnings,
        List<string> warnings)
    {
        if (isInlined ||
            memberAccessors.IsReadSatisfiedByAutoAccessor(methodName, logicalName, isBackingField, fieldOwnerFull, fieldDeclaringFullType) ||
            HasField(perMethodCs.FieldReads, fieldOwnerFull, fieldDeclaringFullType, logicalName))
        {
            return;
        }

        var warnKey = $"read:{methodDeclaringFullType}.{methodName}:{fieldDeclaringFullType}.{logicalName}";
        if (reportedWarnings.Add(warnKey))
        {
            warnings.Add(
                $"{evidenceKindCapitalized} field read of '{fieldOwnerFull}.{logicalName}'{offsetNote} not observed in C# method '{methodName}' (verify no wrong sibling field or dropped branch).");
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

    private static bool HasField(
        HashSet<(string TypeFull, string FieldLogical)> set,
        string ownerFull,
        string declaringFullType,
        string logicalName) =>
        set.Contains((declaringFullType, logicalName)) ||
        set.Contains((ownerFull, logicalName));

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

        var declFull = RoslynSymbolHelper.NormalizeShadowedTypeFull(declSym, ctx.ShadowedFullName, ctx.StrippedTarget);
        var declMangledPrefix = Il2CppNameHelper.MangleIl2CppName(declFull) + "_";
        return !arg0Type.StartsWith(declMangledPrefix, StringComparison.Ordinal);
    }

    private static NativeMethodBinding ParseFallbackNativeName(string nativeName, string strippedTarget)
    {
        if (!Il2CppNameHelper.TryParseNativeMethodName(nativeName, out var decl, out var mName))
            return new NativeMethodBinding(strippedTarget, nativeName, false, null);

        return new NativeMethodBinding(decl, mName, mName == ".cctor", null);
    }
}
