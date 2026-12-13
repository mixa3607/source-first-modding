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

    private static readonly HashSet<string> SerializedFieldAttributes = new(StringComparer.Ordinal)
    {
        "UnityEngine.SerializeField",
        "UnityEngine.SerializeReference",
        "UnityEngine.Serialization.FormerlySerializedAsAttribute",
        "System.Runtime.Serialization.DataMemberAttribute",
        "Newtonsoft.Json.JsonPropertyAttribute",
        "System.Text.Json.Serialization.JsonPropertyNameAttribute",
        "System.Xml.Serialization.XmlElementAttribute",
        "System.Xml.Serialization.XmlAttributeAttribute",
    };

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

    public static string? GetPrivateMemberRenameDisallowReason(
        ISymbol symbol,
        SyntaxTree targetTree,
        SyntaxNode root,
        SemanticModel model,
        IReadOnlySet<string> stringLiterals,
        int? line = null)
    {
        if (symbol is not (IFieldSymbol or IMethodSymbol))
            return FormatMemberReason("not a field or method", symbol, line);

        if (symbol.DeclaredAccessibility != Accessibility.Private || symbol.IsImplicitlyDeclared)
            return FormatMemberReason("member is not explicitly private", symbol, line);

        if (!UninformativeNames.IsObfuscatedIdentifier(symbol.Name))
            return FormatMemberReason("member name is not an obfuscated identifier", symbol, line);

        if (symbol.ContainingType is null)
            return FormatMemberReason("missing containing type", symbol, line);

        for (var cur = symbol.ContainingType; cur is not null; cur = cur.ContainingType)
        {
            if (cur.DeclaringSyntaxReferences.Length == 0 ||
                cur.DeclaringSyntaxReferences.Any(r => r.SyntaxTree != targetTree) ||
                cur.Locations.Any(l => !l.IsInSource || l.SourceTree != targetTree))
            {
                return FormatMemberReason("enclosing type spans multiple files (partial)", symbol, line);
            }
        }

        if (symbol is IFieldSymbol field)
        {
            if (field.IsFixedSizeBuffer)
                return FormatMemberReason("fixed-size buffer field", symbol, line);

            foreach (var attr in field.GetAttributes())
            {
                var fullName = attr.AttributeClass?.ToDisplayString();
                if (fullName is not null && SerializedFieldAttributes.Contains(fullName))
                    return FormatMemberReason($"decorated with serialization attribute [{attr.AttributeClass!.Name}]", symbol, line);
            }
        }
        else if (symbol is IMethodSymbol method)
        {
            if (method.MethodKind != MethodKind.Ordinary)
                return FormatMemberReason("special or compiler method", symbol, line);

            if (method.IsOverride || method.IsVirtual || method.IsAbstract || method.IsExtern ||
                !method.ExplicitInterfaceImplementations.IsEmpty)
            {
                return FormatMemberReason("virtual, override, extern, or interface implementation method", symbol, line);
            }

            foreach (var attr in method.GetAttributes())
            {
                var fullName = attr.AttributeClass?.ToDisplayString();
                if (string.Equals(fullName, "System.Runtime.InteropServices.DllImportAttribute", StringComparison.Ordinal))
                    return FormatMemberReason("extern [DllImport] method", symbol, line);
                if (string.Equals(fullName, "System.Runtime.CompilerServices.MethodImplAttribute", StringComparison.Ordinal) &&
                    attr.ConstructorArguments.Length > 0 &&
                    attr.ConstructorArguments[0].Value is int options &&
                    (options & 4096) != 0)
                {
                    return FormatMemberReason("InternalCall method", symbol, line);
                }
            }
        }

        if (stringLiterals.Contains(symbol.Name))
            return FormatMemberReason("name appears in a string literal in this assembly", symbol, line);

        foreach (var nameNode in root.DescendantNodes().OfType<SimpleNameSyntax>())
        {
            if (!string.Equals(nameNode.Identifier.ValueText, symbol.Name, StringComparison.Ordinal))
                continue;
            if (!IsInsideNameof(nameNode, model))
                continue;
            var sym = model.GetSymbolInfo(nameNode).Symbol;
            if (sym is not null &&
                (SymbolEqualityComparer.Default.Equals(sym, symbol) ||
                 SymbolEqualityComparer.Default.Equals(sym.OriginalDefinition, symbol)))
            {
                return FormatMemberReason("referenced inside nameof(...)", symbol, line);
            }
        }

        return null;
    }

    private static string FormatMemberReason(string reason, ISymbol symbol, int? line) =>
        line.HasValue
            ? $"Forbidden rename: private {CodeInspector.GetSymbolKindName(symbol)} '{symbol.Name}' at line {line.Value}: {reason}."
            : reason;

    public static Dictionary<ISymbol, List<SimpleNameSyntax>> CollectAllReferencesInFile(
        SyntaxNode root,
        SemanticModel model,
        IEnumerable<ISymbol> targets)
    {
        var targetSet = new HashSet<ISymbol>(targets, SymbolEqualityComparer.Default);
        var map = new Dictionary<ISymbol, List<SimpleNameSyntax>>(SymbolEqualityComparer.Default);
        if (targetSet.Count == 0)
            return map;

        var hasMemberTargets = targetSet.Any(s => s is IFieldSymbol or IMethodSymbol);

        foreach (var nameNode in root.DescendantNodes().OfType<SimpleNameSyntax>())
        {
            if (!hasMemberTargets)
            {
                if (nameNode is not IdentifierNameSyntax)
                    continue;
                if (nameNode.Parent is MemberAccessExpressionSyntax ma && ma.Name == nameNode)
                    continue;
            }

            var sym = model.GetSymbolInfo(nameNode).Symbol;
            if (sym is null)
                continue;

            ISymbol? matched = null;
            if (targetSet.Contains(sym))
                matched = sym;
            else if (targetSet.Contains(sym.OriginalDefinition))
                matched = sym.OriginalDefinition;

            if (matched is null)
                continue;

            if (matched is ILocalSymbol or IParameterSymbol &&
                nameNode.Parent is MemberAccessExpressionSyntax maLocal && maLocal.Name == nameNode)
            {
                continue;
            }

            if (!map.TryGetValue(matched, out var list))
            {
                list = [];
                map[matched] = list;
            }

            list.Add(nameNode);
        }

        return map;
    }

    public static void ValidateScopeCollisions(
        List<SymbolDecl> allDecls,
        Dictionary<ISymbol, string> renamedSymbolNewName,
        List<string> errors)
    {
        var declsByCallable = allDecls
            .Where(d => d.Symbol is ILocalSymbol or IParameterSymbol)
            .GroupBy(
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

    public static void ValidatePrivateMemberCollisions(
        List<(RenameEntry Entry, SymbolDecl Decl)> resolvedRenames,
        Dictionary<ISymbol, string> renamedSymbolNewName,
        List<string> errors)
    {
        foreach (var (entry, decl) in resolvedRenames)
        {
            if (decl.Symbol is not (IFieldSymbol or IMethodSymbol))
                continue;

            var containingType = decl.Symbol.ContainingType;
            if (containingType is null)
                continue;

            if (string.Equals(containingType.Name, entry.New, StringComparison.Ordinal))
            {
                errors.Add(
                    $"Member collision: renaming '{decl.Symbol.Name}' (line {decl.Line}) to '{entry.New}' " +
                    $"matches enclosing type name '{containingType.Name}'.");
                continue;
            }

            if (containingType.TypeParameters.Any(tp => string.Equals(tp.Name, entry.New, StringComparison.Ordinal)))
            {
                errors.Add(
                    $"Member collision: renaming '{decl.Symbol.Name}' (line {decl.Line}) to '{entry.New}' " +
                    $"conflicts with type parameter '{entry.New}' on '{containingType.Name}'.");
                continue;
            }

            var collided = false;
            foreach (var member in containingType.GetMembers())
            {
                if (member.IsImplicitlyDeclared)
                    continue;
                if (SymbolEqualityComparer.Default.Equals(member, decl.Symbol))
                    continue;

                var effectiveName = renamedSymbolNewName.TryGetValue(member, out var mapped)
                    ? mapped
                    : member.Name;
                if (string.Equals(effectiveName, entry.New, StringComparison.Ordinal))
                {
                    errors.Add(
                        $"Member collision: renaming '{decl.Symbol.Name}' (line {decl.Line}) to '{entry.New}' " +
                        $"conflicts with existing member '{member.Name}' on '{containingType.Name}'.");
                    collided = true;
                    break;
                }
            }

            if (collided)
                continue;

            for (var baseType = containingType.BaseType; baseType is not null; baseType = baseType.BaseType)
            {
                var baseConflict = baseType.GetMembers(entry.New)
                    .FirstOrDefault(m => !m.IsImplicitlyDeclared && m.DeclaredAccessibility != Accessibility.Private);
                if (baseConflict is not null)
                {
                    errors.Add(
                        $"Member collision: renaming '{decl.Symbol.Name}' (line {decl.Line}) to '{entry.New}' " +
                        $"would hide inherited member '{baseType.Name}.{baseConflict.Name}'.");
                    break;
                }
            }
        }
    }

    public static void ValidateReferencesAndShadowing(
        SymbolDecl decl,
        RenameEntry entry,
        List<SimpleNameSyntax> refs,
        List<SymbolDecl> allDecls,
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

            if (IsUnnamedAnonymousObjectMember(idNode))
            {
                var line = idNode.GetLocation().GetLineSpan().StartLinePosition.Line + 1;
                errors.Add(
                    $"Cannot rename '{entry.Old}' to '{entry.New}': used as unnamed anonymous-type member at line {line}.");
            }
        }

        if (decl.Symbol is IFieldSymbol or IMethodSymbol)
        {
            ValidatePrivateMemberShadowing(decl, entry.New, refs, allDecls, renamedSymbolNewName, errors);
            return;
        }

        var scopeRoot = FindScopeNode(decl.DeclNode);
        ValidateNoShadowingInScope(scopeRoot, decl, entry.New, model, renamedSymbolNewName, errors);
    }

    private static bool IsUnnamedAnonymousObjectMember(SimpleNameSyntax idNode)
    {
        if (idNode.Parent is AnonymousObjectMemberDeclaratorSyntax { NameEquals: null, })
            return true;
        if (idNode.Parent is MemberAccessExpressionSyntax ma &&
            ma.Name == idNode &&
            ma.Parent is AnonymousObjectMemberDeclaratorSyntax { NameEquals: null, })
        {
            return true;
        }

        return false;
    }

    private static void ValidatePrivateMemberShadowing(
        SymbolDecl memberDecl,
        string newName,
        List<SimpleNameSyntax> refs,
        List<SymbolDecl> allDecls,
        Dictionary<ISymbol, string> renamedSymbolNewName,
        List<string> errors)
    {
        var localOrParamDecls = allDecls
            .Where(d => d.Symbol is ILocalSymbol or IParameterSymbol)
            .Select(d => (Decl: d, EffectiveName: renamedSymbolNewName.TryGetValue(d.Symbol, out var mapped) ? mapped : d.Symbol.Name))
            .Where(x => string.Equals(x.EffectiveName, newName, StringComparison.Ordinal))
            .Select(x => (x.Decl, Scope: FindScopeNode(x.Decl.DeclNode)))
            .ToList();

        if (localOrParamDecls.Count == 0)
            return;

        foreach (var idNode in refs)
        {
            if (idNode.Parent is MemberAccessExpressionSyntax ma && ma.Name == idNode)
                continue;
            if (idNode.Parent is MemberBindingExpressionSyntax mb && mb.Name == idNode)
                continue;
            if (idNode.Parent is AssignmentExpressionSyntax
                {
                    Parent: InitializerExpressionSyntax { RawKind: (int)SyntaxKind.ObjectInitializerExpression, },
                } objInit && objInit.Left == idNode)
            {
                continue;
            }

            foreach (var (localDecl, scope) in localOrParamDecls)
            {
                if (!scope.Span.Contains(idNode.Span))
                    continue;

                var line = idNode.GetLocation().GetLineSpan().StartLinePosition.Line + 1;
                errors.Add(
                    $"Shadowing conflict: renaming '{memberDecl.Symbol.Name}' (line {memberDecl.Line}) to '{newName}' " +
                    $"would be shadowed by {CodeInspector.GetSymbolKindName(localDecl.Symbol)} '{localDecl.Symbol.Name}' (line {localDecl.Line}) at line {line}.");
                return;
            }
        }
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

    private static bool IsInsideNameof(SimpleNameSyntax id, SemanticModel model)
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
