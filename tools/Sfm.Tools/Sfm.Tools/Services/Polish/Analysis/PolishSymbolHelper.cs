using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Sfm.Tools.Services.Polish.Analysis;

public sealed record SymbolDecl(
    ISymbol Symbol,
    SyntaxToken DeclToken,
    SyntaxNode DeclNode,
    (string TypeName, string MethodName, string[] ParameterTypes) Owner,
    int Line);

public static class PolishSymbolHelper
{
    public static IEnumerable<(ISymbol Symbol, SyntaxToken IdentifierToken)> EnumerateLocalAndParameterDeclarations(
        SyntaxNode root,
        SemanticModel model)
    {
        foreach (var node in root.DescendantNodes())
        {
            switch (node)
            {
                case VariableDeclaratorSyntax vd:
                    if (model.GetDeclaredSymbol(vd) is ILocalSymbol local)
                        yield return (local, vd.Identifier);
                    break;

                case SingleVariableDesignationSyntax svd:
                    if (model.GetDeclaredSymbol(svd) is ILocalSymbol designLocal)
                        yield return (designLocal, svd.Identifier);
                    break;

                case ForEachStatementSyntax fes:
                    if (model.GetDeclaredSymbol(fes) is { } feLocal)
                        yield return (feLocal, fes.Identifier);
                    break;

                case CatchDeclarationSyntax cd when cd.Identifier.IsKind(SyntaxKind.IdentifierToken):
                    if (model.GetDeclaredSymbol(cd) is { } catchLocal)
                        yield return (catchLocal, cd.Identifier);
                    break;

                case ParameterSyntax ps:
                    if (model.GetDeclaredSymbol(ps) is { } param)
                        yield return (param, ps.Identifier);
                    break;
            }
        }
    }

    public static IEnumerable<(ISymbol Symbol, SyntaxToken IdentifierToken)> EnumeratePrivateMemberDeclarations(
        SyntaxNode root,
        SemanticModel model)
    {
        foreach (var node in root.DescendantNodes())
        {
            switch (node)
            {
                case FieldDeclarationSyntax fd:
                    foreach (var v in fd.Declaration.Variables)
                    {
                        if (model.GetDeclaredSymbol(v) is IFieldSymbol
                            {
                                DeclaredAccessibility: Accessibility.Private,
                                IsImplicitlyDeclared: false,
                            } field)
                        {
                            yield return (field, v.Identifier);
                        }
                    }

                    break;

                case MethodDeclarationSyntax md:
                    if (model.GetDeclaredSymbol(md) is
                        {
                            DeclaredAccessibility: Accessibility.Private,
                            IsImplicitlyDeclared: false,
                            MethodKind: MethodKind.Ordinary,
                        } method)
                    {
                        yield return (method, md.Identifier);
                    }

                    break;
            }
        }
    }

    public static string GetSymbolKindName(ISymbol symbol) => symbol switch
    {
        ILocalSymbol => "local",
        IParameterSymbol => "parameter",
        IFieldSymbol => "field",
        IMethodSymbol => "method",
        _ => "unknown",
    };

    public static (string TypeName, string MethodName, string[] ParameterTypes) DescribeOwner(ISymbol symbol)
    {
        if (symbol is IFieldSymbol field)
            return (FormatNestedTypeName(field.ContainingType), "", []);

        if (symbol is IMethodSymbol method)
        {
            var methodParamTypes = method.Parameters
                .Select(p => p.Type.ToDisplayString(SymbolDisplayFormat.MinimallyQualifiedFormat))
                .ToArray();
            return (FormatNestedTypeName(method.ContainingType), method.Name, methodParamTypes);
        }

        var owner = GetEnclosingCallableOrMember(symbol);
        var typeName = FormatNestedTypeName(owner?.ContainingType ?? symbol.ContainingType);

        if (owner is IMethodSymbol m)
        {
            var paramTypes = m.Parameters
                .Select(p => p.Type.ToDisplayString(SymbolDisplayFormat.MinimallyQualifiedFormat))
                .ToArray();
            return (typeName, m.Name, paramTypes);
        }

        if (owner is IPropertySymbol prop)
        {
            var paramTypes = prop.Parameters
                .Select(p => p.Type.ToDisplayString(SymbolDisplayFormat.MinimallyQualifiedFormat))
                .ToArray();
            return (typeName, prop.Name, paramTypes);
        }

        return (typeName, owner?.Name ?? "<unknown>", []);
    }

    public static ISymbol? GetEnclosingCallableOrMember(ISymbol symbol)
    {
        var cur = symbol.ContainingSymbol;
        while (cur is IMethodSymbol { MethodKind: MethodKind.AnonymousFunction or MethodKind.LocalFunction, } inner)
            cur = inner.ContainingSymbol;
        return cur;
    }

    public static string FormatNestedTypeName(INamedTypeSymbol? type)
    {
        if (type is null)
            return "";
        var parts = new Stack<string>();
        for (var cur = type; cur is not null; cur = cur.ContainingType)
            parts.Push(cur.Name);
        return string.Join('.', parts);
    }

    public static bool IsNonPrivateCallable(IMethodSymbol method)
    {
        if (method.MethodKind is MethodKind.AnonymousFunction or MethodKind.LocalFunction)
            return false;
        return method.DeclaredAccessibility != Accessibility.Private;
    }

    public static bool IsInsideNameof(SimpleNameSyntax id, SemanticModel model)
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
