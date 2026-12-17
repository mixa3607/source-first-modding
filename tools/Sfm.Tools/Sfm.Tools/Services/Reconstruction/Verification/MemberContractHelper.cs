using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Sfm.Tools.Services.Reconstruction.Verification;

internal sealed record CandidateMemberIndex(
    Dictionary<string, IFieldSymbol> FieldsByName,
    Dictionary<string, IPropertySymbol> PropertiesByName,
    Dictionary<string, IEventSymbol> EventsByName,
    HashSet<(string Name, int ParamCount)> Methods);

internal static class MemberContractHelper
{
    public static CandidateMemberIndex IndexCandidateMembers(INamedTypeSymbol symbol)
    {
        var fieldsByName = symbol.GetMembers()
            .OfType<IFieldSymbol>()
            .GroupBy(f => f.Name, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);
        var propsByName = symbol.GetMembers()
            .OfType<IPropertySymbol>()
            .GroupBy(p => p.Name, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);
        var eventsByName = symbol.GetMembers()
            .OfType<IEventSymbol>()
            .GroupBy(e => e.Name, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);

        var methods = new HashSet<(string Name, int ParamCount)>();
        foreach (var m in symbol.GetMembers().OfType<IMethodSymbol>())
        {
            if (m.MethodKind is not (
                MethodKind.Ordinary
                or MethodKind.Constructor
                or MethodKind.DelegateInvoke
                or MethodKind.PropertyGet
                or MethodKind.PropertySet
                or MethodKind.EventAdd
                or MethodKind.EventRemove
                or MethodKind.UserDefinedOperator
                or MethodKind.Conversion
                or MethodKind.Destructor
                or MethodKind.ExplicitInterfaceImplementation))
            {
                continue;
            }

            methods.Add((m.Name, m.Parameters.Length));
            if (m.MethodKind == MethodKind.ExplicitInterfaceImplementation)
            {
                var dot = m.Name.LastIndexOf('.');
                if (dot >= 0)
                    methods.Add((m.Name[(dot + 1)..], m.Parameters.Length));
            }
        }

        return new CandidateMemberIndex(fieldsByName, propsByName, eventsByName, methods);
    }

    public static void VerifyPrivateSetterAssignments(
        INamedTypeSymbol targetSymbol,
        CSharpCompilation compilation,
        SyntaxTree syntaxTree,
        HashSet<string> serializedBackingProps,
        List<string> mismatches)
    {
        var model = compilation.GetSemanticModel(syntaxTree);
        var root = syntaxTree.GetRoot();
        var readProps = new HashSet<IPropertySymbol>(SymbolEqualityComparer.Default);
        var writtenProps = new HashSet<IPropertySymbol>(SymbolEqualityComparer.Default);

        foreach (var idNode in root.DescendantNodes().OfType<IdentifierNameSyntax>())
        {
            if (model.GetSymbolInfo(idNode).Symbol is not IPropertySymbol prop)
                continue;
            if (!SymbolEqualityComparer.Default.Equals(prop.ContainingType, targetSymbol))
                continue;

            ExpressionSyntax exprNode = idNode;
            if (exprNode.Parent is MemberAccessExpressionSyntax ma && ma.Name == exprNode)
                exprNode = ma;
            var parent = exprNode.Parent;

            var isWrite = (parent is AssignmentExpressionSyntax assign && ReferenceEquals(assign.Left, exprNode))
                          || parent is PrefixUnaryExpressionSyntax
                          {
                              RawKind: (int)SyntaxKind.PreIncrementExpression
                              or (int)SyntaxKind.PreDecrementExpression,
                          }
                          || parent is PostfixUnaryExpressionSyntax
                          {
                              RawKind: (int)SyntaxKind.PostIncrementExpression
                              or (int)SyntaxKind.PostDecrementExpression,
                          };

            if (isWrite) writtenProps.Add(prop);
            else readProps.Add(prop);
        }

        foreach (var prop in targetSymbol.GetMembers().OfType<IPropertySymbol>())
        {
            if (prop.SetMethod is not { DeclaredAccessibility: Accessibility.Private, })
                continue;
            // Auto-property check: compiler-generated backing field exists on targetSymbol
            var backingField = targetSymbol.GetMembers().OfType<IFieldSymbol>()
                .FirstOrDefault(f => f.IsImplicitlyDeclared && SymbolEqualityComparer.Default.Equals(f.AssociatedSymbol, prop));
            if (backingField is null)
                continue;

            // Unity-serialized auto-properties ([field: SerializeField]) or initialized properties need no C# assignment.
            if (serializedBackingProps.Contains(prop.Name) ||
                backingField.GetAttributes().Any(a =>
                    string.Equals(a.AttributeClass?.Name, "SerializeField", StringComparison.Ordinal)) ||
                prop.DeclaringSyntaxReferences.Any(r =>
                    r.GetSyntax() is PropertyDeclarationSyntax { Initializer: not null, }))
            {
                continue;
            }

            if (readProps.Contains(prop) && !writtenProps.Contains(prop))
            {
                mismatches.Add(
                    $"Auto-property '{prop.Name}' has a private setter and is read, but is never assigned anywhere in Candidate.cs (check native writes to '<{prop.Name}>k__BackingField').");
            }
        }
    }
}
