using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Sfm.Tools.Services.Il2Cpp;
using Sfm.Tools.Services.Reconstruction.Analysis;
using Sfm.Tools.Services.Roslyn;

namespace Sfm.Tools.Services.Reconstruction.Verification;

internal sealed class InlinedFactsBag
{
    public List<(double Value, int NBytes)> FloatValues { get; } = [];
    public HashSet<(bool IsStatic, string OwnerMangled, int Offset)> OwnWriteOffsets { get; } = [];
    public HashSet<int> Arg0WriteOffsets { get; } = [];
    public HashSet<(bool IsStatic, string OwnerMangled, int Offset)> OwnReadOffsets { get; } = [];
    public HashSet<int> Arg0ReadOffsets { get; } = [];
    public HashSet<(string OwnerMangled, int Offset)> OtherWriteOffsets { get; } = [];
    public bool HasCatch { get; set; }

    public void AddFrom(ExtraMethodFacts extra, IReadOnlyDictionary<string, INamedTypeSymbol> ownMangledInst)
    {
        if (extra.CatchCount > 0)
            HasCatch = true;

        var extraArg0IsOwnOrBase =
            !string.IsNullOrEmpty(extra.Arg0Type) && ownMangledInst.ContainsKey(extra.Arg0Type);

        foreach (var fc in extra.FloatConstants)
            FloatValues.Add((fc.Value, fc.NBytes));

        foreach (var fa in extra.FieldAccesses)
        {
            if (fa.Tainted || fa.Kind == "ref")
                continue;
            var isOwnOrBaseArg0 = fa.IsArg0 && !fa.IsStatic &&
                (extraArg0IsOwnOrBase || (!string.IsNullOrEmpty(fa.OwnerType) && ownMangledInst.ContainsKey(fa.OwnerType)));
            var end = fa.Offset + Math.Max(fa.Size, 1);
            var isWrite = fa.Kind is "write" or "rw";
            var isRead = fa.Kind is "read" or "rw";

            for (var off = fa.Offset; off < end; off++)
            {
                if (isWrite)
                {
                    if (isOwnOrBaseArg0) Arg0WriteOffsets.Add(off);
                    if (!string.IsNullOrEmpty(fa.OwnerType))
                    {
                        OwnWriteOffsets.Add((fa.IsStatic, fa.OwnerType, off));
                        if (!fa.IsStatic)
                            OtherWriteOffsets.Add((fa.OwnerType, off));
                    }
                }

                if (isRead)
                {
                    if (isOwnOrBaseArg0) Arg0ReadOffsets.Add(off);
                    if (!string.IsNullOrEmpty(fa.OwnerType))
                        OwnReadOffsets.Add((fa.IsStatic, fa.OwnerType, off));
                }
            }
        }
    }
}

internal sealed class SemanticVerificationContext
{
    public required Il2CppIndex Index { get; init; }
    public required Il2CppFieldLayout Layout { get; init; }
    public required CSharpCompilation Compilation { get; init; }
    public required SyntaxTree SyntaxTree { get; init; }
    public required SemanticModel Model { get; init; }
    public required string Assembly { get; init; }
    public required IReadOnlySet<string>? UserAssemblies { get; init; }
    public required string ShadowedFullName { get; init; }
    public required string StrippedTarget { get; init; }
    public required Dictionary<string, INamedTypeSymbol> OwnTypeTree { get; init; }
    public required Dictionary<string, INamedTypeSymbol> OwnMangledInst { get; init; }
    public required Dictionary<string, INamedTypeSymbol> OwnMangledStatic { get; init; }
    public required HashSet<(string TypeFull, string Name)> AutoPropGetters { get; init; }
    public required HashSet<(string TypeFull, string Name)> AutoPropSetters { get; init; }
    public required HashSet<(string TypeFull, string Name)> Events { get; init; }
    public required HashSet<string> BaseUserTypeFullNames { get; init; }
    public required CSharpFactsBag ClassWideCs { get; init; }
    public required InlinedFactsBag ClassWideInlined { get; init; }
    public required IReadOnlyList<ExtraMethodFacts>? ExtraCalleeFacts { get; init; }
    public required List<string> Mismatches { get; init; }
    public required List<string> Warnings { get; init; }

    public HashSet<string> ReportedMismatches { get; } = new(StringComparer.Ordinal);
    public HashSet<string> ReportedWarnings { get; } = new(StringComparer.Ordinal);

    private readonly Dictionary<IMethodSymbol, CSharpFactsBag> _methodFactsCache = new(SymbolEqualityComparer.Default);
    private readonly Dictionary<INamedTypeSymbol, List<Il2CppFieldSlot>> _instLayoutCache = new(SymbolEqualityComparer.Default);
    private readonly Dictionary<INamedTypeSymbol, List<Il2CppFieldSlot>> _staticLayoutCache = new(SymbolEqualityComparer.Default);
    private readonly Dictionary<(string FullType, string MethodName), HashSet<long>> _externalMethodVaCache = new();
    private Dictionary<string, INamedTypeSymbol>? _otherUserTypesByMangledStem;

    public List<Il2CppFieldSlot> GetInstanceLayout(INamedTypeSymbol s)
    {
        if (!_instLayoutCache.TryGetValue(s, out var l))
        {
            l = Layout.BuildInstanceLayout(s, ShadowedFullName, StrippedTarget);
            _instLayoutCache[s] = l;
        }

        return l;
    }

    public List<Il2CppFieldSlot> GetStaticLayout(INamedTypeSymbol s)
    {
        if (!_staticLayoutCache.TryGetValue(s, out var l))
        {
            l = Layout.BuildStaticLayout(s, ShadowedFullName, StrippedTarget);
            _staticLayoutCache[s] = l;
        }

        return l;
    }

    public INamedTypeSymbol? ResolveOtherGameType(string mangledOwner)
    {
        string stem;
        if (mangledOwner.EndsWith("_Fields", StringComparison.Ordinal))
            stem = mangledOwner[..^7];
        else if (mangledOwner.EndsWith("_o", StringComparison.Ordinal))
            stem = mangledOwner[..^2];
        else
            return null;

        _otherUserTypesByMangledStem ??= BuildUserTypeMangledIndex();
        return _otherUserTypesByMangledStem.GetValueOrDefault(stem);
    }

    public CSharpFactsBag? GetMethodWithInlining(
        INamedTypeSymbol declSym,
        string methodName,
        int? paramCount,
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
            combined.MergeFrom(mf);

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

    public InlinedFactsBag GetInlinedFactsForMethod(CSharpFactsBag? perMethodCs, bool isCtor)
    {
        if (ExtraCalleeFacts is null || ExtraCalleeFacts.Count == 0)
            return ClassWideInlined;
        if (perMethodCs is null)
            return ClassWideInlined;

        var hasImplicitBaseCtor = isCtor && BaseUserTypeFullNames.Count > 0;
        if (perMethodCs.CalledExternalMethods.Count == 0 && !hasImplicitBaseCtor)
            return new InlinedFactsBag();

        var allowedVas = new HashSet<long>();
        var allowedKeys = new HashSet<(string TypeFull, string MethodName)>();
        foreach (var (extType, extMethod, _) in perMethodCs.CalledExternalMethods)
        {
            allowedKeys.Add((extType, extMethod));
            foreach (var va in ResolveExternalMethodVas(extType, extMethod))
                allowedVas.Add(va);
        }

        if (hasImplicitBaseCtor)
        {
            foreach (var bt in BaseUserTypeFullNames)
            {
                allowedKeys.Add((bt, ".ctor"));
                foreach (var va in ResolveExternalMethodVas(bt, ".ctor"))
                    allowedVas.Add(va);
            }
        }

        var scoped = new InlinedFactsBag();
        foreach (var extra in ExtraCalleeFacts)
        {
            if (MatchesAllowedCallee(extra, allowedVas, allowedKeys))
                scoped.AddFrom(extra, OwnMangledInst);
        }

        return scoped;
    }

    private Dictionary<string, INamedTypeSymbol> BuildUserTypeMangledIndex()
    {
        var index = new Dictionary<string, INamedTypeSymbol>(StringComparer.Ordinal);
        foreach (var refAsm in Compilation.SourceModule.ReferencedAssemblySymbols)
        {
            if (!IsUserAssembly(refAsm.Name, Assembly, UserAssemblies))
                continue;
            IndexNamespaceTypes(refAsm.GlobalNamespace, index);
        }

        return index;
    }

    private static void IndexNamespaceTypes(INamespaceSymbol ns, Dictionary<string, INamedTypeSymbol> index)
    {
        foreach (var type in ns.GetTypeMembers())
            IndexTypeRecursive(type, index);

        foreach (var childNs in ns.GetNamespaceMembers())
            IndexNamespaceTypes(childNs, index);
    }

    private static void IndexTypeRecursive(INamedTypeSymbol type, Dictionary<string, INamedTypeSymbol> index)
    {
        var full = RoslynSymbolHelper.NormalizeShadowedTypeFull(type, "", "");
        index.TryAdd(Il2CppNameHelper.MangleIl2CppName(full), type);

        foreach (var nested in type.GetTypeMembers())
            IndexTypeRecursive(nested, index);
    }

    private static bool IsUserAssembly(string name, string targetAssembly, IReadOnlySet<string>? userAssemblies) =>
        userAssemblies is not null
            ? userAssemblies.Contains(name)
            : string.Equals(name, targetAssembly, StringComparison.Ordinal)
              || string.Equals(name, "Assembly-CSharp", StringComparison.Ordinal);

    private HashSet<long> ResolveExternalMethodVas(string fullType, string methodName)
    {
        var key = (fullType, methodName);
        if (_externalMethodVaCache.TryGetValue(key, out var cached))
            return cached;

        var vas = Index.ResolveMethodVas(fullType, methodName);
        _externalMethodVaCache[key] = vas;
        return vas;
    }

    private static bool MatchesAllowedCallee(
        ExtraMethodFacts extra,
        HashSet<long> allowedVas,
        HashSet<(string TypeFull, string MethodName)> allowedKeys)
    {
        if (extra.Address != 0 && allowedVas.Contains(extra.Address))
            return true;

        if (!Il2CppNameHelper.TryParseNativeMethodName(extra.Name, out var decl, out var mName))
            return false;

        if (allowedKeys.Contains((decl, mName)))
            return true;

        var shortDecl = decl.Contains('.') ? decl[(decl.LastIndexOf('.') + 1)..] : decl;
        foreach (var (calledType, calledMethod) in allowedKeys)
        {
            if (!string.Equals(calledMethod, mName, StringComparison.Ordinal))
                continue;
            var calledShort = calledType.Contains('.')
                ? calledType[(calledType.LastIndexOf('.') + 1)..]
                : calledType;
            if (string.Equals(calledShort, shortDecl, StringComparison.Ordinal))
                return true;
        }

        return false;
    }

    private CSharpFactsBag GetSingleMethodFacts(IMethodSymbol m)
    {
        var orig = m.OriginalDefinition;
        if (_methodFactsCache.TryGetValue(orig, out var cached))
            return cached;

        var bag = new CSharpFactsBag();
        _methodFactsCache[orig] = bag;

        foreach (var declRef in orig.DeclaringSyntaxReferences)
        {
            var node = declRef.GetSyntax();
            if (node.SyntaxTree != SyntaxTree) continue;
            CSharpFactExtractor.CollectFromNode(node, Model, Compilation, ShadowedFullName, StrippedTarget, bag, null);
        }

        // Constructors also execute field/property initializers declared on their containing type
        if (orig.MethodKind is MethodKind.Constructor or MethodKind.StaticConstructor &&
            orig.ContainingType is { } ct)
        {
            var wantStatic = orig.MethodKind == MethodKind.StaticConstructor;
            foreach (var declRef in ct.DeclaringSyntaxReferences)
            {
                if (declRef.GetSyntax() is not TypeDeclarationSyntax tds || tds.SyntaxTree != SyntaxTree)
                    continue;
                foreach (var member in tds.Members)
                {
                    if (member is BaseFieldDeclarationSyntax fds &&
                        fds.Modifiers.Any(SyntaxKind.StaticKeyword) == wantStatic)
                    {
                        foreach (var v in fds.Declaration.Variables)
                        {
                            if (v.Initializer is not null)
                                CSharpFactExtractor.CollectFromNode(v.Initializer, Model, Compilation, ShadowedFullName, StrippedTarget, bag, null);
                        }
                    }
                    else if (member is PropertyDeclarationSyntax pds &&
                             pds.Initializer is not null &&
                             pds.Modifiers.Any(SyntaxKind.StaticKeyword) == wantStatic)
                    {
                        CSharpFactExtractor.CollectFromNode(pds.Initializer, Model, Compilation, ShadowedFullName, StrippedTarget, bag, null);
                    }
                }
            }
        }

        return bag;
    }
}
