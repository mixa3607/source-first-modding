using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Sfm.Tools.Commands.Polish;

internal static class RenameSafetyValidator
{
    private static readonly HashSet<string> ReservedContextualIdentifiers =
    [
        "var", "dynamic", "nameof", "nint", "nuint", "_",
    ];

    public static bool IsValidTargetIdentifier(string name, out string error)
    {
        if (!SyntaxFacts.IsValidIdentifier(name))
        {
            error = "not a valid C# identifier";
            return false;
        }

        if (SyntaxFacts.GetKeywordKind(name) != SyntaxKind.None)
        {
            error = "is a C# reserved keyword";
            return false;
        }

        if (ReservedContextualIdentifiers.Contains(name))
        {
            error = "is a restricted contextual identifier";
            return false;
        }

        error = "";
        return true;
    }

    public static string? GetParameterRenameDisallowReason(
        IParameterSymbol param,
        HashSet<IParameterSymbol> namedArgIndex,
        bool forbidNonPrivateParameters,
        string assemblyName,
        string? ownerTypeName = null,
        int? line = null)
    {
        if (param.ContainingSymbol is IMethodSymbol method)
        {
            if (method.MethodKind == MethodKind.DelegateInvoke)
            {
                return line.HasValue
                    ? $"Forbidden rename: parameter '{param.Name}' belongs to a delegate signature at line {line.Value}."
                    : "delegate signature parameter";
            }

            if (CodeInspector.IsNonPrivateCallable(method))
            {
                if (forbidNonPrivateParameters)
                {
                    return line.HasValue
                        ? $"Forbidden rename: parameter '{param.Name}' belongs to non-private method '{method.Name}' at line {line.Value}."
                        : $"parameter belongs to non-private method '{method.Name}'";
                }

                if (CodeInspector.IsParameterBlockedByNamedArgs(param, namedArgIndex))
                {
                    return line.HasValue
                        ? $"Forbidden rename: parameter '{param.Name}' of '{ownerTypeName}.{method.Name}' " +
                          $"is referenced by a named argument call-site in {assemblyName}."
                        : $"parameter is referenced by a named argument call-site in {assemblyName}";
                }
            }
        }
        else if (param.ContainingSymbol is IPropertySymbol &&
                 (forbidNonPrivateParameters || CodeInspector.IsParameterBlockedByNamedArgs(param, namedArgIndex)))
        {
            return line.HasValue
                ? $"Forbidden rename: indexer parameter '{param.Name}' at line {line.Value} cannot be renamed safely."
                : "indexer parameter is referenced by a named argument";
        }

        return null;
    }

    public static Dictionary<ISymbol, List<IdentifierNameSyntax>> CollectAllReferencesInFile(
        SyntaxNode root,
        SemanticModel model,
        IEnumerable<ISymbol> targets)
    {
        var targetSet = new HashSet<ISymbol>(targets, SymbolEqualityComparer.Default);
        var map = new Dictionary<ISymbol, List<IdentifierNameSyntax>>(SymbolEqualityComparer.Default);
        if (targetSet.Count == 0)
            return map;

        foreach (var id in root.DescendantNodes().OfType<IdentifierNameSyntax>())
        {
            if (id.Parent is MemberAccessExpressionSyntax ma && ma.Name == id)
                continue;

            var sym = model.GetSymbolInfo(id).Symbol;
            if (sym is not null && targetSet.Contains(sym))
            {
                if (!map.TryGetValue(sym, out var list))
                {
                    list = [];
                    map[sym] = list;
                }

                list.Add(id);
            }
        }

        return map;
    }

    public static void ValidateScopeCollisions(
        List<SymbolDecl> allDecls,
        Dictionary<ISymbol, string> renamedSymbolNewName,
        List<string> errors)
    {
        var declsByCallable = allDecls.GroupBy(
            d => CodeInspector.GetEnclosingCallableOrMember(d.Symbol),
            SymbolEqualityComparer.Default);

        foreach (var group in declsByCallable)
        {
            var members = group.ToList();
            for (var i = 0; i < members.Count; i++)
            {
                var a = members[i];
                var aRenamed = renamedSymbolNewName.TryGetValue(a.Symbol, out var aNew);
                var aEffName = aRenamed ? aNew! : a.Symbol.Name;

                for (var j = i + 1; j < members.Count; j++)
                {
                    var b = members[j];
                    var bRenamed = renamedSymbolNewName.TryGetValue(b.Symbol, out var bNew);
                    if (!aRenamed && !bRenamed)
                        continue;

                    var bEffName = bRenamed ? bNew! : b.Symbol.Name;
                    if (!string.Equals(aEffName, bEffName, StringComparison.Ordinal))
                        continue;

                    if (AreScopesOverlapping(a.DeclNode, b.DeclNode))
                    {
                        errors.Add(
                            $"Scope collision: '{a.Symbol.Name}' (line {a.Line}) and '{b.Symbol.Name}' (line {b.Line}) " +
                            $"would both be named '{aEffName}' in overlapping scopes.");
                    }
                }
            }
        }
    }

    public static void ValidateReferencesAndShadowing(
        SymbolDecl decl,
        RenameEntry entry,
        List<IdentifierNameSyntax> refs,
        SemanticModel model,
        Dictionary<ISymbol, string> renamedSymbolNewName,
        List<string> errors)
    {
        foreach (var idNode in refs)
        {
            if (IsInsideNameof(idNode, model))
            {
                var line = idNode.GetLocation().GetLineSpan().StartLinePosition.Line + 1;
                errors.Add(
                    $"Cannot rename '{entry.Old}' to '{entry.New}': used inside nameof(...) at line {line}.");
            }

            if (idNode.Parent is AnonymousObjectMemberDeclaratorSyntax { NameEquals: null, })
            {
                var line = idNode.GetLocation().GetLineSpan().StartLinePosition.Line + 1;
                errors.Add(
                    $"Cannot rename '{entry.Old}' to '{entry.New}': used as unnamed anonymous-type member at line {line}.");
            }
        }

        var scopeRoot = FindScopeNode(decl.DeclNode);
        ValidateNoShadowingInScope(scopeRoot, decl, entry.New, model, renamedSymbolNewName, errors);
    }

    private static bool AreScopesOverlapping(SyntaxNode nodeA, SyntaxNode nodeB)
    {
        var scopeA = FindScopeNode(nodeA);
        var scopeB = FindScopeNode(nodeB);
        return scopeA == scopeB ||
               scopeA.Span.Contains(scopeB.Span) ||
               scopeB.Span.Contains(scopeA.Span);
    }

    private static SyntaxNode FindScopeNode(SyntaxNode declNode)
    {
        if (declNode is ParameterSyntax)
        {
            for (var cur = declNode.Parent; cur is not null; cur = cur.Parent)
            {
                if (cur is BaseMethodDeclarationSyntax or LocalFunctionStatementSyntax
                    or AnonymousFunctionExpressionSyntax or IndexerDeclarationSyntax or TypeDeclarationSyntax)
                {
                    return cur;
                }
            }
        }

        if (declNode is ForEachStatementSyntax or CatchDeclarationSyntax)
            return declNode is CatchDeclarationSyntax ? declNode.Parent ?? declNode : declNode;

        for (var cur = declNode.Parent; cur is not null; cur = cur.Parent)
        {
            if (cur is BlockSyntax or ForStatementSyntax or ForEachStatementSyntax or UsingStatementSyntax
                or SwitchSectionSyntax or BaseMethodDeclarationSyntax or LocalFunctionStatementSyntax
                or AnonymousFunctionExpressionSyntax or AccessorDeclarationSyntax)
            {
                return cur;
            }
        }

        return declNode.SyntaxTree.GetRoot();
    }

    private static void ValidateNoShadowingInScope(
        SyntaxNode scopeRoot,
        SymbolDecl decl,
        string newName,
        SemanticModel model,
        Dictionary<ISymbol, string> renamedSymbolNewName,
        List<string> errors)
    {
        foreach (var id in scopeRoot.DescendantNodes().OfType<IdentifierNameSyntax>())
        {
            if (!string.Equals(id.Identifier.ValueText, newName, StringComparison.Ordinal))
                continue;

            if (id.Parent is MemberAccessExpressionSyntax ma && ma.Name == id)
                continue;
            if (id.Parent is MemberBindingExpressionSyntax mb && mb.Name == id)
                continue;
            if (id.Parent is AssignmentExpressionSyntax
                {
                    Parent: InitializerExpressionSyntax { RawKind: (int)SyntaxKind.ObjectInitializerExpression, },
                } objInitAssign && objInitAssign.Left == id)
            {
                continue;
            }

            if (id.Parent is NameColonSyntax nc && nc.Name == id)
                continue;
            if (id.Parent is NameEqualsSyntax ne && ne.Name == id)
                continue;

            var sym = model.GetSymbolInfo(id).Symbol;
            if (sym is null)
                continue;

            if (SymbolEqualityComparer.Default.Equals(sym, decl.Symbol))
                continue;
            if (renamedSymbolNewName.TryGetValue(sym, out var otherNew) &&
                !string.Equals(otherNew, newName, StringComparison.Ordinal))
            {
                continue;
            }

            var line = id.GetLocation().GetLineSpan().StartLinePosition.Line + 1;
            errors.Add(
                $"Shadowing conflict: renaming '{decl.Symbol.Name}' (line {decl.Line}) to '{newName}' " +
                $"would shadow '{sym.Kind}' '{sym.ToDisplayString(SymbolDisplayFormat.MinimallyQualifiedFormat)}' used unqualified at line {line}.");
            return;
        }
    }

    private static bool IsInsideNameof(IdentifierNameSyntax id, SemanticModel model)
    {
        for (var cur = id.Parent; cur is not null; cur = cur.Parent)
        {
            if (cur is InvocationExpressionSyntax inv &&
                inv.Expression is IdentifierNameSyntax { Identifier.ValueText: "nameof", } &&
                model.GetConstantValue(inv).HasValue)
            {
                return true;
            }

            if (cur is StatementSyntax)
                break;
        }

        return false;
    }
}
