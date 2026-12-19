using AsmResolver.DotNet;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Sfm.Tools.Services.Il2Cpp;
using Sfm.Tools.Services.Mono;
using Sfm.Tools.Services.Roslyn;

namespace Sfm.Tools.Services.Reconstruction.Verification;

internal sealed class MemberContractVerifier(AttributeContractVerifier attributeVerifier)
{
    private readonly AttributeContractVerifier _attributeVerifier = attributeVerifier;

    private sealed record ExpectedFieldContract(string Name, string Description);

    private sealed record ExpectedMethodContract(string Name, int ParamCount, string Description);

    private sealed record CandidateMemberIndex(
        Dictionary<string, IFieldSymbol> FieldsByName,
        Dictionary<string, IPropertySymbol> PropertiesByName,
        Dictionary<string, IEventSymbol> EventsByName,
        HashSet<(string Name, int ParamCount)> Methods);

    public List<string> VerifyIl2Cpp(
        Il2CppIndex index,
        string fullType,
        CSharpCompilation compilation,
        SyntaxTree syntaxTree,
        string assembly,
        string cpp2ilOutputDir)
    {
        var typeRow = index.FindRequiredAssemblyType(fullType, assembly);

        var fields = index.GetFields(typeRow.Id)
            .Select(f => new ExpectedFieldContract(f.Name, f.Declaration))
            .ToList();

        var methods = index.GetMethods(typeRow.Id)
            .Select(m => new ExpectedMethodContract(m.Name, m.ParamCount, m.Declaration))
            .ToList();

        return Verify(
            fields,
            methods,
            isEnum: string.Equals(typeRow.Kind, "enum", StringComparison.Ordinal),
            fullType,
            compilation,
            syntaxTree,
            cpp2ilOutputDir,
            assembly);
    }

    public List<string> VerifyMono(
        string managedDir,
        TypeDefinition refType,
        string fullType,
        CSharpCompilation compilation,
        SyntaxTree syntaxTree,
        string assembly = "Assembly-CSharp")
    {
        var fields = new List<ExpectedFieldContract>();
        foreach (var field in refType.Fields)
        {
            var fname = field.Name?.Value ?? "";
            if (string.IsNullOrEmpty(fname))
                continue;

            if (TypeNameHelper.TryExtractBackingPropertyName(fname, out var propName))
            {
                if (!TypeNameHelper.IsValidCSharpIdentifier(propName))
                    continue;
            }
            else if (!TypeNameHelper.IsCompilerGeneratedName(fname) &&
                     !TypeNameHelper.IsValidCSharpIdentifier(fname))
            {
                continue;
            }

            fields.Add(new ExpectedFieldContract(fname, $"{field.Signature?.FieldType} {fname}"));
        }

        var methods = new List<ExpectedMethodContract>();
        foreach (var method in refType.Methods)
        {
            // Skip PrivateScope (obfuscator proxy thunks like ConfuserEx $PST06000...) and non-C#-identifier names.
            if (MonoProxyResolver.IsPrivateScope(method))
                continue;

            var mName = method.Name?.Value ?? "";
            if (string.IsNullOrEmpty(mName) || !TypeNameHelper.IsValidCSharpMethodName(mName))
                continue;

            methods.Add(new ExpectedMethodContract(mName, method.Parameters.Count, method.Signature?.ToString() ?? ""));
        }

        return Verify(fields, methods, refType.IsEnum, fullType, compilation, syntaxTree, managedDir, assembly);
    }

    private List<string> Verify(
        IReadOnlyList<ExpectedFieldContract> expectedFields,
        IReadOnlyList<ExpectedMethodContract> expectedMethods,
        bool isEnum,
        string fullType,
        CSharpCompilation compilation,
        SyntaxTree syntaxTree,
        string refDir,
        string assembly)
    {
        var mismatches = new List<string>();
        var symbol = compilation.Assembly.GetTypeByMetadataName(TypeNameHelper.ToMetadataName(fullType));
        if (symbol is null)
        {
            mismatches.Add($"Type '{fullType}' not found in candidate compilation (check namespace and class name).");
            return mismatches;
        }

        var members = IndexCandidateMembers(symbol);
        var effectiveIsEnum = isEnum || symbol.TypeKind == TypeKind.Enum;

        foreach (var field in expectedFields)
        {
            var fname = field.Name;
            if (TypeNameHelper.TryExtractBackingPropertyName(fname, out var propName))
            {
                if (!members.PropertiesByName.ContainsKey(propName) && !members.FieldsByName.ContainsKey(fname))
                    mismatches.Add($"Missing property '{propName}' (backing field '{fname}').");
            }
            else if (!TypeNameHelper.IsCompilerGeneratedName(fname) &&
                     !(effectiveIsEnum && string.Equals(fname, "value__", StringComparison.Ordinal)))
            {
                if (!members.FieldsByName.ContainsKey(fname) && !members.EventsByName.ContainsKey(fname))
                    mismatches.Add($"Missing field '{fname}' ({field.Description}).");
            }
        }

        // Verify all non-compiler-generated custom attributes (plus [Serializable] / [NonSerialized])
        // against the reference assembly metadata, including auto-property [field: ...] attributes.
        var serializedBackingProps = _attributeVerifier.Verify(
            refDir, assembly, fullType, symbol, mismatches);

        // Detect private-setter auto-properties that are read inside Candidate.cs without ever being assigned.
        VerifyPrivateSetterAssignments(symbol, compilation, syntaxTree, serializedBackingProps, mismatches);

        foreach (var method in expectedMethods)
        {
            var mName = method.Name;
            var memberName = TypeNameHelper.GetShortName(mName);
            if (mName == ".cctor" || memberName.Contains('<') || memberName.Contains('>'))
                continue;
            if (!members.Methods.Contains((mName, method.ParamCount)) &&
                !(mName.LastIndexOf('.') > 0 && members.Methods.Contains((memberName, method.ParamCount))))
            {
                mismatches.Add($"Missing method '{mName}' with {method.ParamCount} parameter(s) ({method.Description}).");
            }
        }

        return mismatches;
    }

    private static CandidateMemberIndex IndexCandidateMembers(INamedTypeSymbol symbol)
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
                var shortName = TypeNameHelper.GetShortName(m.Name);
                if (!string.Equals(shortName, m.Name, StringComparison.Ordinal))
                    methods.Add((shortName, m.Parameters.Length));
            }
        }

        return new CandidateMemberIndex(fieldsByName, propsByName, eventsByName, methods);
    }

    private static void VerifyPrivateSetterAssignments(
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
            var backingField = RoslynSymbolHelper.FindBackingField(targetSymbol, prop);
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
