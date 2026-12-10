using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Operations;
using Microsoft.Data.Sqlite;

namespace Sfm.Tools.Commands.Reconstruction.Verification;

internal static class SemanticFactVerifier
{
    private sealed class CSharpFactsBag
    {
        public HashSet<(string TypeFull, string FieldLogical)> FieldReads { get; } = [];
        public HashSet<(string TypeFull, string FieldLogical)> FieldWrites { get; } = [];
        public HashSet<double> FloatValues { get; } = [];
        public HashSet<long> IntValues { get; } = [];
        public HashSet<IMethodSymbol> CalledOwnMethods { get; } = new(SymbolEqualityComparer.Default);
        public int CatchCount { get; set; }
    }

    public static void Verify(
        SqliteConnection con,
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

        // Only run v2 semantic checks if any method actually carries schema v2 Ctree facts
        if (!methods.Any(m => m.FieldAccesses.Length > 0 || m.FloatConstants.Length > 0 || m.CatchCount > 0))
            return;

        var strippedTarget = TypeNameHelper.StripGenericArgs(fullType);
        var targetShortName = strippedTarget.Contains('.')
            ? strippedTarget[(strippedTarget.LastIndexOf('.') + 1)..]
            : strippedTarget;
        var shadowedFullName = $"__TargetShadowed.__Shadowed_{targetShortName}";

        var layout = new Il2CppFieldLayout(con, assembly);
        var bindingsByVa = layout.LoadMethodBindings(fullType);
        var baseClassVas = layout.LoadBaseMethodVas(targetSymbol, shadowedFullName, strippedTarget);

        // Build map of target type + nested types + target assembly base types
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

        // Also register target assembly base types so base-class field writes/reads resolve and implicit base ctors are requested in pass 2
        for (var bt = targetSymbol.BaseType; bt is not null && bt.SpecialType != SpecialType.System_Object; bt = bt.BaseType)
        {
            if (!IsTargetAssemblyOrCandidate(bt, assembly))
                break;
            var btFull = Il2CppFieldLayout.NormalizeTypeFull(bt, shadowedFullName, strippedTarget);
            var mangled = Il2CppFieldLayout.MangleIl2CppName(btFull);
            ownMangledInst.TryAdd(mangled + "_o", bt);
            ownMangledInst.TryAdd(mangled + "_Fields", bt);
            ownMangledStatic.TryAdd(mangled + "_StaticFields", bt);

            foreach (var ctor in bt.InstanceConstructors)
                calledExternalMethods.Add((btFull, ".ctor", ctor.OriginalDefinition.Parameters.Length));
        }

        // Collect auto-properties and events on target type tree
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

        // Collect class-wide C# facts from Candidate.cs
        var model = compilation.GetSemanticModel(syntaxTree);
        var root = syntaxTree.GetRoot();
        var classWideCs = new CSharpFactsBag();
        CollectFromNode(root, model, compilation, shadowedFullName, strippedTarget, classWideCs, calledExternalMethods);

        // Cache per-method C# facts lazily
        var methodFactsCache = new Dictionary<IMethodSymbol, CSharpFactsBag>(SymbolEqualityComparer.Default);
        CSharpFactsBag GetSingleMethodFacts(IMethodSymbol m)
        {
            var orig = m.OriginalDefinition;
            if (methodFactsCache.TryGetValue(orig, out var cached))
                return cached;

            var bag = new CSharpFactsBag();
            methodFactsCache[orig] = bag;

            foreach (var declRef in orig.DeclaringSyntaxReferences)
            {
                var node = declRef.GetSyntax();
                if (node.SyntaxTree != syntaxTree) continue;
                CollectFromNode(node, model, compilation, shadowedFullName, strippedTarget, bag, null);
            }

            // Constructors also execute field/property initializers declared on their containing type
            if (orig.MethodKind is MethodKind.Constructor or MethodKind.StaticConstructor &&
                orig.ContainingType is { } ct)
            {
                var wantStatic = orig.MethodKind == MethodKind.StaticConstructor;
                foreach (var declRef in ct.DeclaringSyntaxReferences)
                {
                    if (declRef.GetSyntax() is not TypeDeclarationSyntax tds || tds.SyntaxTree != syntaxTree)
                        continue;
                    foreach (var member in tds.Members)
                    {
                        if (member is BaseFieldDeclarationSyntax fds &&
                            fds.Modifiers.Any(SyntaxKind.StaticKeyword) == wantStatic)
                        {
                            foreach (var v in fds.Declaration.Variables)
                            {
                                if (v.Initializer is not null)
                                    CollectFromNode(v.Initializer, model, compilation, shadowedFullName, strippedTarget, bag, null);
                            }
                        }
                        else if (member is PropertyDeclarationSyntax pds &&
                                 pds.Initializer is not null &&
                                 pds.Modifiers.Any(SyntaxKind.StaticKeyword) == wantStatic)
                        {
                            CollectFromNode(pds.Initializer, model, compilation, shadowedFullName, strippedTarget, bag, null);
                        }
                    }
                }
            }

            return bag;
        }

        CSharpFactsBag? GetMethodWithInlining(INamedTypeSymbol declSym, string methodName, int? paramCount,
            out List<IMethodSymbol> matchedSymbols)
        {
            matchedSymbols = [];
            foreach (var m in declSym.GetMembers().OfType<IMethodSymbol>())
            {
                var mName = m.Name;
                if (m.MethodKind == MethodKind.ExplicitInterfaceImplementation)
                {
                    var dot = mName.LastIndexOf('.');
                    if (dot >= 0) mName = mName[(dot + 1)..];
                }

                if (mName != methodName) continue;
                if (paramCount is { } pc && m.Parameters.Length != pc) continue;
                matchedSymbols.Add(m.OriginalDefinition);
            }

            if (matchedSymbols.Count == 0 && paramCount is not null)
            {
                foreach (var m in declSym.GetMembers().OfType<IMethodSymbol>())
                {
                    if (m.Name == methodName) matchedSymbols.Add(m.OriginalDefinition);
                }
            }

            if (matchedSymbols.Count == 0)
                return null;

            var combined = new CSharpFactsBag();
            var visited = new HashSet<IMethodSymbol>(SymbolEqualityComparer.Default);
            var queue = new Queue<(IMethodSymbol Sym, int Depth)>();
            foreach (var m in matchedSymbols)
            {
                if (visited.Add(m))
                    queue.Enqueue((m, 0));
            }

            while (queue.Count > 0)
            {
                var (cur, depth) = queue.Dequeue();
                var mf = GetSingleMethodFacts(cur);
                MergeBag(combined, mf);

                if (depth >= 3) continue;
                foreach (var callee in mf.CalledOwnMethods)
                {
                    var orig = callee.OriginalDefinition;
                    if (visited.Add(orig))
                        queue.Enqueue((orig, depth + 1));
                }
            }

            return combined;
        }

        // Collect 2nd-pass inlined facts from extraCalleeFacts (native bodies of external/base methods actually called by Candidate.cs)
        var inlinedFloatValues = new List<(double Value, int NBytes)>();
        var inlinedOwnWriteOffsets = new HashSet<(bool IsStatic, string OwnerMangled, int Offset)>();
        var inlinedArg0WriteOffsets = new HashSet<int>();
        var inlinedOwnReadOffsets = new HashSet<(bool IsStatic, string OwnerMangled, int Offset)>();
        var inlinedArg0ReadOffsets = new HashSet<int>();
        var inlinedOtherWriteOffsets = new HashSet<(string OwnerMangled, int Offset)>();
        var inlinedHasCatch = false;

        if (extraCalleeFacts is not null)
        {
            foreach (var extra in extraCalleeFacts)
            {
                if (extra.CatchCount > 0)
                    inlinedHasCatch = true;

                var extraArg0IsOwnOrBase =
                    !string.IsNullOrEmpty(extra.Arg0Type) && ownMangledInst.ContainsKey(extra.Arg0Type);

                foreach (var fc in extra.FloatConstants)
                    inlinedFloatValues.Add((fc.Value, fc.NBytes));

                foreach (var fa in extra.FieldAccesses)
                {
                    if (fa.Tainted || fa.Kind == "ref") continue;
                    var isOwnOrBaseArg0 = fa.IsArg0 && !fa.IsStatic &&
                        (extraArg0IsOwnOrBase || (!string.IsNullOrEmpty(fa.OwnerType) && ownMangledInst.ContainsKey(fa.OwnerType)));
                    var end = fa.Offset + Math.Max(fa.Size, 1);
                    var isWrite = fa.Kind is "write" or "rw";
                    var isRead = fa.Kind is "read" or "rw";
                    for (var off = fa.Offset; off < end; off++)
                    {
                        if (isWrite)
                        {
                            if (isOwnOrBaseArg0) inlinedArg0WriteOffsets.Add(off);
                            if (!string.IsNullOrEmpty(fa.OwnerType))
                            {
                                inlinedOwnWriteOffsets.Add((fa.IsStatic, fa.OwnerType, off));
                                if (!fa.IsStatic)
                                    inlinedOtherWriteOffsets.Add((fa.OwnerType, off));
                            }
                        }

                        if (isRead)
                        {
                            if (isOwnOrBaseArg0) inlinedArg0ReadOffsets.Add(off);
                            if (!string.IsNullOrEmpty(fa.OwnerType))
                                inlinedOwnReadOffsets.Add((fa.IsStatic, fa.OwnerType, off));
                        }
                    }
                }
            }
        }

        var otherMangledCache = new Dictionary<string, INamedTypeSymbol?>(StringComparer.Ordinal);
        INamedTypeSymbol? ResolveOtherGameType(string mangledOwner)
        {
            if (otherMangledCache.TryGetValue(mangledOwner, out var cached))
                return cached;

            INamedTypeSymbol? resolved = null;
            if (mangledOwner.EndsWith("_o", StringComparison.Ordinal) ||
                mangledOwner.EndsWith("_Fields", StringComparison.Ordinal))
            {
                var stem = mangledOwner.EndsWith("_Fields", StringComparison.Ordinal)
                    ? mangledOwner[..^7]
                    : mangledOwner[..^2];

                foreach (var refAsm in compilation.SourceModule.ReferencedAssemblySymbols)
                {
                    if (!IsUserAssembly(refAsm.Name, assembly, userAssemblies))
                        continue;
                    resolved = FindTypeByMangledName(refAsm.GlobalNamespace, stem);
                    if (resolved is not null)
                        break;
                }
            }

            otherMangledCache[mangledOwner] = resolved;
            return resolved;
        }

        var instLayoutCache = new Dictionary<INamedTypeSymbol, List<Il2CppFieldSlot>>(SymbolEqualityComparer.Default);
        var staticLayoutCache = new Dictionary<INamedTypeSymbol, List<Il2CppFieldSlot>>(SymbolEqualityComparer.Default);

        List<Il2CppFieldSlot> GetInstanceLayout(INamedTypeSymbol s)
        {
            if (!instLayoutCache.TryGetValue(s, out var l))
            {
                l = layout.BuildInstanceLayout(s, shadowedFullName, strippedTarget);
                instLayoutCache[s] = l;
            }

            return l;
        }

        List<Il2CppFieldSlot> GetStaticLayout(INamedTypeSymbol s)
        {
            if (!staticLayoutCache.TryGetValue(s, out var l))
            {
                l = layout.BuildStaticLayout(s, shadowedFullName, strippedTarget);
                staticLayoutCache[s] = l;
            }

            return l;
        }

        var reportedMismatches = new HashSet<string>(StringComparer.Ordinal);
        var reportedWarnings = new HashSet<string>(StringComparer.Ordinal);

        foreach (var native in methods)
        {
            // Method COMDAT-folded identically onto a base-class method/constructor (e.g. empty Derived..ctor -> Base..ctor)
            if (native.Address != 0 && baseClassVas.Contains(native.Address))
                continue;

            var methodBindings = bindingsByVa.TryGetValue(native.Address, out var blist) && blist.Count > 0
                ? blist
                : [ParseFallbackNativeName(native.Name, strippedTarget),];

            // Use the primary binding for this method (if COMDAT-shared within same class, check each distinct binding)
            var binding = methodBindings[0];
            var isCompilerGenOwner = binding.DeclaringFullType.Contains('<') || binding.DeclaringFullType.Contains('>');
            var isCompilerGenMethod = binding.MethodName.Contains('<') || binding.MethodName.Contains('>');
            var declSym = !isCompilerGenOwner && ownTypeTree.TryGetValue(binding.DeclaringFullType, out var ds) ? ds : null;

            CSharpFactsBag? perMethodCs = null;
            List<IMethodSymbol> matchedCsMethods = [];
            var canCheckPerMethod = !isCompilerGenOwner && !isCompilerGenMethod && declSym is not null;
            if (canCheckPerMethod)
            {
                perMethodCs = GetMethodWithInlining(declSym!, binding.MethodName, binding.ParamCount, out matchedCsMethods);
                if (perMethodCs is null)
                    canCheckPerMethod = false;
            }

            // Detect x64 ABI retstr (struct returned by hidden pointer in arg0)
            var returnsHiddenStruct = matchedCsMethods.Any(m => Il2CppFieldLayout.IsStructReturnedByHiddenPtr(m.ReturnType));
            var isStaticStructBuilder = binding.IsStatic && returnsHiddenStruct;
            var isCtor = binding.MethodName is ".ctor" or ".cctor";

            // 1 & 3. Own-field writes (FAIL: class-wide + per-method) and own-field reads (WARN: per-method, non-packed)
            foreach (var fa in native.FieldAccesses)
            {
                if (fa.Tainted || fa.Kind == "ref")
                    continue;

                INamedTypeSymbol? ownerSym;
                var isClassInstance = false;

                if (fa.IsStatic)
                {
                    if (string.IsNullOrEmpty(fa.OwnerType) || !ownMangledStatic.TryGetValue(fa.OwnerType, out ownerSym))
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
                    if (!ownMangledInst.TryGetValue(fa.OwnerType, out ownerSym))
                    {
                        // Check 1b: Packed multi-byte store on ANOTHER game-assembly object (e.g. *(_QWORD*)&settings->encryptionType = 0)
                        // When C# writes >=1 of the fields covered by the packed store, every other writable sibling field must also be written.
                        if (fa.Kind is "write" or "rw" && fa.Size >= 2 && ResolveOtherGameType(fa.OwnerType) is { } otherSym)
                        {
                            var otherLayout = GetInstanceLayout(otherSym);
                            var otherHits = Il2CppFieldLayout.ResolveOverlappingFields(otherLayout, fa.Offset, fa.Size)
                                .Where(f => !f.IsCompilerGenerated && !f.IsExternalInaccessible && f.CanWrite)
                                .ToList();
                            if (otherHits.Count > 1)
                            {
                                var otherFull = Il2CppFieldLayout.NormalizeTypeFull(otherSym, shadowedFullName, strippedTarget);
                                var checkBag = canCheckPerMethod ? perMethodCs! : classWideCs;
                                var anyWritten = otherHits.Any(f => HasField(checkBag.FieldWrites, otherFull, f));
                                if (anyWritten)
                                {
                                    foreach (var otherField in otherHits)
                                    {
                                        if (HasField(checkBag.FieldWrites, otherFull, otherField))
                                            continue;
                                        if (IsOtherFieldOffsetInlined(otherField, fa.OwnerType, inlinedOtherWriteOffsets))
                                            continue;

                                        var scopeKey = canCheckPerMethod
                                            ? $"other-packed:{binding.DeclaringFullType}.{binding.MethodName}:{otherFull}.{otherField.LogicalName}"
                                            : $"other-packed:class:{otherFull}.{otherField.LogicalName}";
                                        if (reportedMismatches.Add(scopeKey))
                                        {
                                            mismatches.Add(
                                                $"Missing native packed {fa.Size}B field write to '{otherFull}.{otherField.LogicalName}' (+0x{otherField.Offset:X}, store at +0x{fa.Offset:X}) in '{binding.MethodName}' (observed in {native.Name}).");
                                        }
                                    }
                                }
                            }
                        }

                        continue;
                    }

                    if (isStaticStructBuilder && SymbolEqualityComparer.Default.Equals(ownerSym, declSym))
                        continue; // Static factory building & returning own struct by value (e.g. SourceMesh.Build)
                    isClassInstance = ownerSym.TypeKind == TypeKind.Class;
                }

                if (isClassInstance && fa.Offset < 0x10)
                    continue; // Il2CppObject header (klass/monitor)

                var ownerFull = Il2CppFieldLayout.NormalizeTypeFull(ownerSym, shadowedFullName, strippedTarget);
                var fieldLayout = fa.IsStatic ? GetStaticLayout(ownerSym) : GetInstanceLayout(ownerSym);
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

                    // Check 1: Own-field WRITE (hard FAIL gate — class-wide AND per-method)
                    if (wantsWrite && field.CanWrite)
                    {
                        // Inside .ctor / .cctor, an explicit zero/null write is redundant with C# default initialization
                        if (isCtor && fa.IsZeroWrite && fa.Kind == "write")
                            goto CheckRead;

                        var satisfiedByAutoAccessor =
                            (field.IsBackingField && binding.MethodName == $"set_{field.LogicalName}" &&
                             (autoPropSetters.Contains((ownerFull, field.LogicalName)) ||
                              autoPropSetters.Contains((field.DeclaringFullType, field.LogicalName)))) ||
                            ((binding.MethodName == $"add_{field.LogicalName}" || binding.MethodName == $"remove_{field.LogicalName}") &&
                             (events.Contains((ownerFull, field.LogicalName)) ||
                              events.Contains((field.DeclaringFullType, field.LogicalName))));

                        if (!satisfiedByAutoAccessor && !IsFieldOffsetInlined(field, fa, inlinedArg0WriteOffsets, inlinedOwnWriteOffsets))
                        {
                            var satisfiedClassWide = HasField(classWideCs.FieldWrites, ownerFull, field);
                            var satisfiedPerMethod = !canCheckPerMethod || HasField(perMethodCs!.FieldWrites, ownerFull, field);

                            if (!satisfiedClassWide || !satisfiedPerMethod)
                            {
                                var scopeKey = canCheckPerMethod
                                    ? $"write:{binding.DeclaringFullType}.{binding.MethodName}:{field.DeclaringFullType}.{field.LogicalName}"
                                    : $"write:class:{field.DeclaringFullType}.{field.LogicalName}";
                                if (reportedMismatches.Add(scopeKey))
                                {
                                    var packedNote = isPacked
                                        ? $", packed {fa.Size}B store at +0x{fa.Offset:X}"
                                        : "";
                                    var backingNote = field.IsBackingField
                                        ? " (auto-property backing field)"
                                        : "";
                                    mismatches.Add(
                                        $"Missing native field write to '{ownerFull}.{field.LogicalName}' (+0x{field.Offset:X}{packedNote}){backingNote} in '{binding.MethodName}' (observed in {native.Name}).");
                                }
                            }
                        }
                    }

                    CheckRead:
                    // Check 3: Own-field READ (soft non-blocking warning — per-method, non-packed only)
                    if (wantsRead && field.CanRead && !isPacked && canCheckPerMethod)
                    {
                        var satisfiedByAutoAccessor =
                            (field.IsBackingField && binding.MethodName == $"get_{field.LogicalName}" &&
                             (autoPropGetters.Contains((ownerFull, field.LogicalName)) ||
                              autoPropGetters.Contains((field.DeclaringFullType, field.LogicalName)))) ||
                            ((binding.MethodName == $"add_{field.LogicalName}" || binding.MethodName == $"remove_{field.LogicalName}") &&
                             (events.Contains((ownerFull, field.LogicalName)) ||
                              events.Contains((field.DeclaringFullType, field.LogicalName))));

                        if (!satisfiedByAutoAccessor &&
                            !HasField(perMethodCs!.FieldReads, ownerFull, field) &&
                            !IsFieldOffsetInlined(field, fa, inlinedArg0ReadOffsets, inlinedOwnReadOffsets))
                        {
                            var warnKey = $"read:{binding.DeclaringFullType}.{binding.MethodName}:{field.DeclaringFullType}.{field.LogicalName}";
                            if (reportedWarnings.Add(warnKey))
                            {
                                warnings.Add(
                                    $"Native field read of '{ownerFull}.{field.LogicalName}' (+0x{field.Offset:X}) not observed in C# method '{binding.MethodName}' (verify no wrong sibling field or dropped branch).");
                            }
                        }
                    }
                }
            }

            // Check 2: Float constants (hard FAIL gate — class-wide)
            foreach (var fc in native.FloatConstants)
            {
                if (IsTrivialOrNoiseFloat(fc.Value))
                    continue;

                if (!MatchesFloat(fc.Value, fc.NBytes, classWideCs, inlinedFloatValues))
                {
                    var key = $"float:{fc.Bits}:{fc.NBytes}";
                    if (reportedMismatches.Add(key))
                    {
                        mismatches.Add(
                            $"Missing native float constant {fc.Value:G9} ({fc.Bits}, {fc.NBytes}B) (observed in {native.Name}).");
                    }
                }
            }

            // Check 4: Real C# try/catch parity (Il2CppExceptionWrapper + il2cpp_class_is_assignable_from)
            if (native.CatchCount > 0 && !inlinedHasCatch)
            {
                var hasCatch = canCheckPerMethod
                    ? perMethodCs!.CatchCount > 0
                    : classWideCs.CatchCount > 0;
                if (!hasCatch)
                {
                    var key = canCheckPerMethod
                        ? $"catch:{binding.DeclaringFullType}.{binding.MethodName}"
                        : $"catch:closure:{native.Address}";
                    if (reportedMismatches.Add(key))
                    {
                        mismatches.Add(
                            $"Native method '{binding.MethodName}' has {native.CatchCount} C# catch handler(s) (observed in {native.Name}), but C# code has no try/catch block.");
                    }
                }
            }
        }
    }

    private static bool IsUserAssembly(string name, string targetAssembly, IReadOnlySet<string>? userAssemblies) =>
        userAssemblies is not null
            ? userAssemblies.Contains(name)
            : string.Equals(name, targetAssembly, StringComparison.Ordinal)
              || string.Equals(name, "Assembly-CSharp", StringComparison.Ordinal);

    private static INamedTypeSymbol? FindTypeByMangledName(INamespaceSymbol ns, string mangledStem)
    {
        foreach (var type in ns.GetTypeMembers())
        {
            var found = FindTypeByMangledNameInType(type, mangledStem);
            if (found is not null)
                return found;
        }

        foreach (var childNs in ns.GetNamespaceMembers())
        {
            var found = FindTypeByMangledName(childNs, mangledStem);
            if (found is not null)
                return found;
        }

        return null;
    }

    private static INamedTypeSymbol? FindTypeByMangledNameInType(INamedTypeSymbol type, string mangledStem)
    {
        var full = Il2CppFieldLayout.NormalizeTypeFull(type, "", "");
        if (string.Equals(Il2CppFieldLayout.MangleIl2CppName(full), mangledStem, StringComparison.Ordinal))
            return type;

        foreach (var nested in type.GetTypeMembers())
        {
            var found = FindTypeByMangledNameInType(nested, mangledStem);
            if (found is not null)
                return found;
        }

        return null;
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

    private static bool IsTrivialOrNoiseFloat(double val)
    {
        if (!double.IsFinite(val)) return true;
        var abs = Math.Abs(val);
        if (abs.Equals(1.0)) return true;
        if (abs < 1e-12 || abs > 1e15) return true;
        return false;
    }

    private static bool MatchesFloat(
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

    private static void CollectFromNode(
        SyntaxNode rootNode,
        SemanticModel model,
        CSharpCompilation compilation,
        string shadowedFullName,
        string strippedTarget,
        CSharpFactsBag target,
        HashSet<(string FullType, string MethodName, int ParamCount)>? calledExternalMethods)
    {
        var opRoots = new List<IOperation>();
        foreach (var desc in rootNode.DescendantNodesAndSelf())
        {
            switch (desc)
            {
                case BaseMethodDeclarationSyntax m when m.Body is not null:
                    if (model.GetOperation(m.Body) is { } mb) opRoots.Add(mb);
                    if (m is ConstructorDeclarationSyntax ctor && ctor.Initializer is not null &&
                        model.GetOperation(ctor.Initializer) is { } ci)
                        opRoots.Add(ci);
                    break;
                case BaseMethodDeclarationSyntax m when m.ExpressionBody is not null:
                    if (model.GetOperation(m.ExpressionBody) is { } meb) opRoots.Add(meb);
                    if (m is ConstructorDeclarationSyntax ctorExpr && ctorExpr.Initializer is not null &&
                        model.GetOperation(ctorExpr.Initializer) is { } cie)
                        opRoots.Add(cie);
                    break;
                case AccessorDeclarationSyntax acc when acc.Body is not null:
                    if (model.GetOperation(acc.Body) is { } ab) opRoots.Add(ab);
                    break;
                case AccessorDeclarationSyntax acc when acc.ExpressionBody is not null:
                    if (model.GetOperation(acc.ExpressionBody) is { } aeb) opRoots.Add(aeb);
                    break;
                case ArrowExpressionClauseSyntax arrow when arrow.Parent is PropertyDeclarationSyntax or IndexerDeclarationSyntax:
                    if (model.GetOperation(arrow) is { } pa) opRoots.Add(pa);
                    break;
                case EqualsValueClauseSyntax eq when eq.Parent is VariableDeclaratorSyntax or PropertyDeclarationSyntax or ParameterSyntax:
                    if (model.GetOperation(eq) is { } eqOp) opRoots.Add(eqOp);
                    break;
            }
        }

        if (rootNode is EqualsValueClauseSyntax or BlockSyntax or ArrowExpressionClauseSyntax)
        {
            if (model.GetOperation(rootNode) is { } rootOp)
                opRoots.Add(rootOp);
        }

        foreach (var opRoot in opRoots)
        {
            foreach (var op in opRoot.DescendantsAndSelf())
                ProcessOperation(op, compilation, shadowedFullName, strippedTarget, target, calledExternalMethods);
        }

        foreach (var fieldDecl in rootNode.DescendantNodesAndSelf().OfType<FieldDeclarationSyntax>())
        {
            if (!fieldDecl.Modifiers.Any(SyntaxKind.ConstKeyword)) continue;
            foreach (var v in fieldDecl.Declaration.Variables)
            {
                if (model.GetDeclaredSymbol(v) is IFieldSymbol { HasConstantValue: true, } fs)
                    RecordConstantValue(fs.ConstantValue, fs.Type, target);
            }
        }

        target.CatchCount += rootNode.DescendantNodesAndSelf().OfType<CatchClauseSyntax>().Count();
    }

    private static void ProcessOperation(
        IOperation op,
        CSharpCompilation compilation,
        string shadowedFullName,
        string strippedTarget,
        CSharpFactsBag target,
        HashSet<(string FullType, string MethodName, int ParamCount)>? calledExternalMethods)
    {
        if (op.ConstantValue.HasValue && op.ConstantValue.Value is not null)
            RecordConstantValue(op.ConstantValue.Value, op.Type, target);

        if (op is IConversionOperation conv &&
            conv.Operand.ConstantValue.HasValue &&
            conv.Operand.ConstantValue.Value is not null &&
            conv.Type is not null)
        {
            RecordConstantValue(conv.Operand.ConstantValue.Value, conv.Type, target);
        }

        switch (op)
        {
            case IFieldInitializerOperation fi:
                foreach (var f in fi.InitializedFields)
                {
                    if (f.IsConst) continue;
                    var tFull = Il2CppFieldLayout.NormalizeTypeFull(f.ContainingType, shadowedFullName, strippedTarget);
                    target.FieldWrites.Add((tFull, f.Name));
                }

                break;

            case IPropertyInitializerOperation pi:
                foreach (var p in pi.InitializedProperties)
                {
                    var tFull = Il2CppFieldLayout.NormalizeTypeFull(p.ContainingType, shadowedFullName, strippedTarget);
                    target.FieldWrites.Add((tFull, p.Name));
                }

                break;

            case IFieldReferenceOperation fr:
                if (!fr.Field.IsConst)
                {
                    var tFull = Il2CppFieldLayout.NormalizeTypeFull(fr.Field.ContainingType, shadowedFullName, strippedTarget);
                    var logicalName = fr.Field.IsImplicitlyDeclared && fr.Field.AssociatedSymbol is IPropertySymbol assocProp
                        ? assocProp.Name
                        : fr.Field.Name;
                    var (isRead, isWrite) = ClassifyMemberUsage(fr, fr.Field.Type.IsValueType);
                    if (isRead) target.FieldReads.Add((tFull, logicalName));
                    if (isWrite) target.FieldWrites.Add((tFull, logicalName));
                }

                break;

            case IPropertyReferenceOperation pr:
                {
                    var prop = pr.Property;
                    var tFull = Il2CppFieldLayout.NormalizeTypeFull(prop.ContainingType, shadowedFullName, strippedTarget);
                    var (isRead, isWrite) = ClassifyMemberUsage(pr, prop.Type.IsValueType);
                    if (isRead) target.FieldReads.Add((tFull, prop.Name));
                    if (isWrite) target.FieldWrites.Add((tFull, prop.Name));

                    if (isRead && prop.GetMethod is { } gm)
                        RecordMethodCall(gm, compilation, shadowedFullName, strippedTarget, target, calledExternalMethods);
                    if (isWrite && prop.SetMethod is { } sm)
                        RecordMethodCall(sm, compilation, shadowedFullName, strippedTarget, target, calledExternalMethods);

                    RecordWellKnownPropertyConstants(tFull, prop.Name, target);
                }

                break;

            case IEventReferenceOperation er:
                {
                    var tFull = Il2CppFieldLayout.NormalizeTypeFull(er.Event.ContainingType, shadowedFullName, strippedTarget);
                    var (isRead, isWrite) = ClassifyMemberUsage(er, isValueType: false);
                    if (isRead || er.Parent is IEventAssignmentOperation)
                        target.FieldReads.Add((tFull, er.Event.Name));
                    if (isWrite || er.Parent is IEventAssignmentOperation)
                        target.FieldWrites.Add((tFull, er.Event.Name));
                }

                break;

            case IEventAssignmentOperation ea:
                if (ea.EventReference is IEventReferenceOperation evRef)
                {
                    var tFull = Il2CppFieldLayout.NormalizeTypeFull(evRef.Event.ContainingType, shadowedFullName, strippedTarget);
                    target.FieldReads.Add((tFull, evRef.Event.Name));
                    target.FieldWrites.Add((tFull, evRef.Event.Name));
                    if (ea.Adds && evRef.Event.AddMethod is { } am)
                        RecordMethodCall(am, compilation, shadowedFullName, strippedTarget, target, calledExternalMethods);
                    if (!ea.Adds && evRef.Event.RemoveMethod is { } rm)
                        RecordMethodCall(rm, compilation, shadowedFullName, strippedTarget, target, calledExternalMethods);
                }

                break;

            case IInvocationOperation inv:
                RecordMethodCall(inv.TargetMethod, compilation, shadowedFullName, strippedTarget, target, calledExternalMethods);
                RecordWellKnownCallConstants(inv, target);
                break;

            case IBinaryOperation bin when bin.OperatorMethod is { } binOpMethod:
                RecordMethodCall(binOpMethod, compilation, shadowedFullName, strippedTarget, target, calledExternalMethods);
                RecordWellKnownMethodConstants(binOpMethod, target);
                break;

            case IUnaryOperation un when un.OperatorMethod is { } unOpMethod:
                RecordMethodCall(unOpMethod, compilation, shadowedFullName, strippedTarget, target, calledExternalMethods);
                RecordWellKnownMethodConstants(unOpMethod, target);
                break;

            case IObjectCreationOperation objCreate:
                if (objCreate.Constructor is { } ctor)
                {
                    RecordMethodCall(ctor, compilation, shadowedFullName, strippedTarget, target, calledExternalMethods);
                    if (ctor.ContainingType is { } ct && Il2CppFieldLayout.FormatSymbolFull(ct) == "UnityEngine.Bounds")
                    {
                        AddFloat(0.5f, target);
                        AddFloat(2f, target);
                    }
                }

                break;

            case IMethodReferenceOperation mref:
                RecordMethodCall(mref.Method, compilation, shadowedFullName, strippedTarget, target, calledExternalMethods);
                break;
        }
    }

    private static void RecordMethodCall(
        IMethodSymbol m,
        CSharpCompilation compilation,
        string shadowedFullName,
        string strippedTarget,
        CSharpFactsBag target,
        HashSet<(string FullType, string MethodName, int ParamCount)>? calledExternalMethods)
    {
        if (SymbolEqualityComparer.Default.Equals(m.ContainingAssembly, compilation.Assembly))
        {
            target.CalledOwnMethods.Add(m.OriginalDefinition);
        }
        else if (calledExternalMethods is not null && m.ContainingType is not null)
        {
            var tFull = Il2CppFieldLayout.NormalizeTypeFull(m.ContainingType, shadowedFullName, strippedTarget);
            if (!string.IsNullOrEmpty(tFull) && !string.IsNullOrEmpty(m.Name))
                calledExternalMethods.Add((tFull, m.Name, m.OriginalDefinition.Parameters.Length));
        }
    }

    private static (bool IsRead, bool IsWrite) ClassifyMemberUsage(IMemberReferenceOperation memberOp, bool isValueType)
    {
        var cur = (IOperation)memberOp;
        var parent = cur.Parent;

        if (isValueType)
        {
            while (parent is IMemberReferenceOperation parentMem && ReferenceEquals(parentMem.Instance, cur))
            {
                cur = parentMem;
                parent = cur.Parent;
            }
        }

        if (parent is ISimpleAssignmentOperation simple && ReferenceEquals(simple.Target, cur))
            return (IsRead: !ReferenceEquals(cur, memberOp), IsWrite: true);

        if (parent is ICompoundAssignmentOperation compound && ReferenceEquals(compound.Target, cur))
            return (true, true);

        if (parent is IIncrementOrDecrementOperation incDec && ReferenceEquals(incDec.Target, cur))
            return (true, true);

        if (parent is ITupleOperation && parent.Parent is IDeconstructionAssignmentOperation deconst &&
            ReferenceEquals(deconst.Target, parent))
            return (false, true);

        if (parent is IArgumentOperation arg && arg.Parameter is not null)
        {
            return arg.Parameter.RefKind switch
            {
                RefKind.Out => (false, true),
                RefKind.Ref => (true, true),
                _ => (true, false),
            };
        }

        if (isValueType && parent is IInvocationOperation inv && ReferenceEquals(inv.Instance, cur))
            return (true, true);

        if (isValueType && parent is IPropertyReferenceOperation idxProp && ReferenceEquals(idxProp.Instance, cur))
        {
            var (_, w) = ClassifyMemberUsage(idxProp, idxProp.Type?.IsValueType ?? false);
            if (w) return (true, true);
        }

        return (true, false);
    }

    private static void RecordConstantValue(object? val, ITypeSymbol? targetType, CSharpFactsBag target)
    {
        switch (val)
        {
            case float f when float.IsFinite(f):
                AddFloat(f, target);
                break;
            case double d when double.IsFinite(d):
                target.FloatValues.Add(d);
                break;
            case sbyte v:
                AddInt(v, targetType, target);
                break;
            case byte v:
                AddInt(v, targetType, target);
                break;
            case short v:
                AddInt(v, targetType, target);
                break;
            case ushort v:
                AddInt(v, targetType, target);
                break;
            case char v:
                AddInt(v, targetType, target);
                break;
            case int v:
                AddInt(v, targetType, target);
                break;
            case uint v:
                AddInt(v, targetType, target);
                AddInt(unchecked((int)v), targetType, target);
                break;
            case long v:
                AddInt(v, targetType, target);
                break;
            case ulong v:
                AddInt(unchecked((long)v), targetType, target);
                break;
        }
    }

    private static void AddFloat(float f, CSharpFactsBag target) => target.FloatValues.Add(f);

    private static void AddInt(long v, ITypeSymbol? targetType, CSharpFactsBag target)
    {
        target.IntValues.Add(v);
        if (targetType?.SpecialType is SpecialType.System_Single or SpecialType.System_Double)
            target.FloatValues.Add(v);
    }

    private static void RecordWellKnownPropertyConstants(string typeFull, string propName, CSharpFactsBag target)
    {
        switch (typeFull, propName)
        {
            case ("UnityEngine.Color", "gray") or ("UnityEngine.Color", "grey"):
                AddFloat(0.5f, target);
                break;
            case ("UnityEngine.Color", "yellow"):
                AddFloat(0.92156863f, target);
                AddFloat(0.015686275f, target);
                break;
            case ("UnityEngine.Mathf", "Epsilon"):
                AddFloat(1.17549435E-38f, target);
                AddFloat(1.401298E-45f, target);
                break;
            case ("UnityEngine.Mathf", "PI"):
                AddFloat(MathF.PI, target);
                break;
            case ("UnityEngine.Mathf", "Deg2Rad"):
                AddFloat(0.0174532924f, target);
                break;
            case ("UnityEngine.Mathf", "Rad2Deg"):
                AddFloat(57.29578f, target);
                break;
            case ("UnityEngine.Vector3", "normalized") or ("UnityEngine.Vector2", "normalized")
                or ("UnityEngine.Vector4", "normalized"):
                AddFloat(1E-05f, target);
                break;
            case ("UnityEngine.Bounds", "size") or ("UnityEngine.Bounds", "extents")
                or ("UnityEngine.Bounds", "min") or ("UnityEngine.Bounds", "max"):
                AddFloat(0.5f, target);
                AddFloat(2f, target);
                break;
            case ("UnityEngine.UI.CanvasScaler", "referenceResolution"):
                AddFloat(1E-05f, target);
                break;
        }
    }

    private static void RecordWellKnownCallConstants(IInvocationOperation inv, CSharpFactsBag target)
    {
        var m = inv.TargetMethod;
        if (m.ContainingType is null) return;
        var tFull = Il2CppFieldLayout.FormatSymbolFull(m.ContainingType);

        if ((tFull == "UnityEngine.Mathf" && m.Name is "Lerp" or "LerpUnclamped" or "InverseLerp") ||
            (tFull == "UnityEngine.Random" && m.Name == "Range"))
        {
            if (inv.Arguments.Length >= 2 &&
                TryGetFloatConst(inv.Arguments[0].Value, out var a) &&
                TryGetFloatConst(inv.Arguments[1].Value, out var b))
            {
                AddFloat((float)(b - a), target);
            }
        }

        RecordWellKnownMethodConstants(m, target);
    }

    private static void RecordWellKnownMethodConstants(IMethodSymbol m, CSharpFactsBag target)
    {
        if (m.ContainingType is null) return;
        var tFull = Il2CppFieldLayout.FormatSymbolFull(m.ContainingType);

        if (tFull == "UnityEngine.Mathf")
        {
            switch (m.Name)
            {
                case "Approximately":
                    AddFloat(1E-06f, target);
                    AddFloat(8f, target);
                    break;
                case "SmoothDamp" or "SmoothDampAngle":
                    AddFloat(0.0001f, target);
                    AddFloat(2f, target);
                    AddFloat(0.48f, target);
                    AddFloat(0.235f, target);
                    break;
                case "Repeat" or "PingPong" or "DeltaAngle" or "LerpAngle" or "MoveTowardsAngle":
                    AddFloat(360f, target);
                    AddFloat(180f, target);
                    break;
            }
        }
        else if (tFull == "UnityEngine.Vector3" || tFull == "UnityEngine.Vector2")
        {
            switch (m.Name)
            {
                case "Normalize" or "get_normalized":
                    AddFloat(1E-05f, target);
                    break;
                case "Angle" or "SignedAngle":
                    AddFloat(1E-15f, target);
                    AddFloat(57.29578f, target);
                    break;
                case "op_Equality" or "op_Inequality":
                    AddFloat(9.99999944E-11f, target);
                    break;
            }
        }
        else if (tFull == "UnityEngine.Quaternion")
        {
            switch (m.Name)
            {
                case "op_Equality" or "op_Inequality":
                    AddFloat(0.999999f, target);
                    break;
                case "Angle":
                    AddFloat(57.29578f, target);
                    AddFloat(2f, target);
                    break;
                case "Euler":
                    AddFloat(0.0174532924f, target);
                    break;
            }
        }
        else if (tFull == "UnityEngine.Color")
        {
            switch (m.Name)
            {
                case "HSVToRGB" or "RGBToHSV":
                    AddFloat(2f, target);
                    AddFloat(4f, target);
                    AddFloat(6f, target);
                    AddFloat(60f, target);
                    AddFloat(360f, target);
                    break;
                case "Lerp" or "LerpUnclamped":
                    AddFloat(0.92156863f - 1f, target);
                    AddFloat(0.015686275f - 1f, target);
                    break;
            }
        }
        else if (tFull == "UnityEngine.Bounds")
        {
            AddFloat(0.5f, target);
            AddFloat(2f, target);
        }
        else if (tFull == "UnityEngine.Splines.SplineUtility")
        {
            AddFloat(6f, target);
            AddFloat(1024f, target);
        }
    }

    private static bool TryGetFloatConst(IOperation op, out double value)
    {
        if (op.ConstantValue.HasValue && op.ConstantValue.Value is not null)
        {
            switch (op.ConstantValue.Value)
            {
                case float f: value = f; return true;
                case double d: value = d; return true;
                case int i: value = i; return true;
            }
        }

        value = 0;
        return false;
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
               string.Equals(asm, "ReconstructCandidate", StringComparison.OrdinalIgnoreCase);
    }

    private static void MergeBag(CSharpFactsBag dst, CSharpFactsBag src)
    {
        dst.FieldReads.UnionWith(src.FieldReads);
        dst.FieldWrites.UnionWith(src.FieldWrites);
        dst.FloatValues.UnionWith(src.FloatValues);
        dst.IntValues.UnionWith(src.IntValues);
        dst.CalledOwnMethods.UnionWith(src.CalledOwnMethods);
        dst.CatchCount += src.CatchCount;
    }

    private static NativeMethodBinding ParseFallbackNativeName(string nativeName, string strippedTarget)
    {
        var sep = nativeName.IndexOf("$$", StringComparison.Ordinal);
        if (sep <= 0)
            return new NativeMethodBinding(strippedTarget, nativeName, false, null);

        var decl = TypeNameHelper.StripGenericArgs(nativeName[..sep]);
        var mName = TypeNameHelper.StripGenericArgs(nativeName[(sep + 2)..]);
        var us = mName.LastIndexOf('_');
        if (us > 0 && long.TryParse(mName[(us + 1)..], out _))
            mName = mName[..us];
        return new NativeMethodBinding(decl, mName, mName == ".cctor", null);
    }
}
