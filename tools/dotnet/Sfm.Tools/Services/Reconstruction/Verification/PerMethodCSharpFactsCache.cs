using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Sfm.Tools.Services.Reconstruction.Analysis;
using Sfm.Tools.Services.Roslyn;

namespace Sfm.Tools.Services.Reconstruction.Verification;

internal sealed class PerMethodCSharpFactsCache(
    CSharpCompilation compilation,
    SyntaxTree syntaxTree,
    SemanticModel model,
    string shadowedFullName,
    string strippedTarget,
    bool includeUnityKnownConstants = true)
{
    private readonly CSharpCompilation _compilation = compilation;
    private readonly SyntaxTree _syntaxTree = syntaxTree;
    private readonly SemanticModel _model = model;
    private readonly string _shadowedFullName = shadowedFullName;
    private readonly string _strippedTarget = strippedTarget;
    private readonly bool _includeUnityKnownConstants = includeUnityKnownConstants;
    private readonly Dictionary<IMethodSymbol, CSharpFactsBag> _methodFactsCache = new(SymbolEqualityComparer.Default);

    public CSharpFactsBag? GetMethodWithInlining(
        INamedTypeSymbol declSym,
        string methodName,
        int? paramCount,
        out List<IMethodSymbol> matchedSymbols,
        bool allowOverloadFallback = true)
    {
        matchedSymbols = [];
        foreach (var m in declSym.GetMembers().OfType<IMethodSymbol>())
        {
            if (GetLookupName(m) != methodName) continue;
            if (paramCount is { } pc && m.Parameters.Length != pc) continue;
            matchedSymbols.Add(m.OriginalDefinition);
        }

        if (matchedSymbols.Count == 0 && allowOverloadFallback && paramCount is not null)
        {
            foreach (var m in declSym.GetMembers().OfType<IMethodSymbol>())
            {
                if (GetLookupName(m) == methodName) matchedSymbols.Add(m.OriginalDefinition);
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

    public CSharpFactsBag GetSingleMethodFacts(IMethodSymbol method)
    {
        var orig = method.OriginalDefinition;
        if (_methodFactsCache.TryGetValue(orig, out var cached))
            return cached;

        var bag = new CSharpFactsBag();
        _methodFactsCache[orig] = bag;

        foreach (var declRef in orig.DeclaringSyntaxReferences)
        {
            var node = declRef.GetSyntax();
            if (node.SyntaxTree != _syntaxTree) continue;
            CSharpFactExtractor.CollectFromNode(
                node, _model, _compilation, _shadowedFullName, _strippedTarget, bag, null, _includeUnityKnownConstants);
        }

        // Constructors also execute field/property initializers declared on their containing type.
        if (orig.MethodKind is MethodKind.Constructor or MethodKind.StaticConstructor &&
            orig.ContainingType is { } ct)
        {
            var wantStatic = orig.MethodKind == MethodKind.StaticConstructor;
            foreach (var declRef in ct.DeclaringSyntaxReferences)
            {
                if (declRef.GetSyntax() is not TypeDeclarationSyntax tds || tds.SyntaxTree != _syntaxTree)
                    continue;
                foreach (var member in tds.Members)
                {
                    if (member is BaseFieldDeclarationSyntax fds &&
                        fds.Modifiers.Any(SyntaxKind.StaticKeyword) == wantStatic)
                    {
                        foreach (var v in fds.Declaration.Variables)
                        {
                            if (v.Initializer is not null)
                            {
                                CSharpFactExtractor.CollectFromNode(
                                    v.Initializer, _model, _compilation, _shadowedFullName, _strippedTarget, bag, null,
                                    _includeUnityKnownConstants);
                            }
                        }
                    }
                    else if (member is PropertyDeclarationSyntax pds &&
                             pds.Initializer is not null &&
                             pds.Modifiers.Any(SyntaxKind.StaticKeyword) == wantStatic)
                    {
                        CSharpFactExtractor.CollectFromNode(
                            pds.Initializer, _model, _compilation, _shadowedFullName, _strippedTarget, bag, null,
                            _includeUnityKnownConstants);
                    }
                }
            }
        }

        return bag;
    }

    private static string GetLookupName(IMethodSymbol method) =>
        method.MethodKind == MethodKind.ExplicitInterfaceImplementation
            ? TypeNameHelper.GetShortName(method.Name)
            : method.Name;
}
