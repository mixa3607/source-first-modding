using System.Runtime.CompilerServices;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Sfm.Tools.Services.Roslyn;

public static class RoslynSymbolHelper
{
    public static string FormatDotFullName(INamedTypeSymbol type)
    {
        var joined = FormatNestedTypeName(type);
        var ns = type.ContainingNamespace is { IsGlobalNamespace: false, } cns ? cns.ToDisplayString() : "";
        return string.IsNullOrEmpty(ns) ? joined : $"{ns}.{joined}";
    }

    public static string FormatNestedTypeName(INamedTypeSymbol type)
    {
        var parts = new Stack<string>();
        for (var cur = type; cur is not null; cur = cur.ContainingType)
            parts.Push(cur.Name);
        return string.Join('.', parts);
    }

    public static string FormatMetadataFullName(INamedTypeSymbol type)
    {
        if (type.ContainingType is not null)
            return $"{FormatMetadataFullName(type.ContainingType)}+{type.MetadataName}";
        var ns = type.ContainingNamespace is { IsGlobalNamespace: false, } cns ? cns.ToDisplayString() : "";
        return string.IsNullOrEmpty(ns) ? type.MetadataName : $"{ns}.{type.MetadataName}";
    }

    public static INamedTypeSymbol GetTopLevelType(INamedTypeSymbol type)
    {
        var top = type;
        while (top.ContainingType is not null)
            top = top.ContainingType;
        return top;
    }

    public static IFieldSymbol? FindBackingField(INamedTypeSymbol containingType, IPropertySymbol property) =>
        containingType.GetMembers()
            .OfType<IFieldSymbol>()
            .FirstOrDefault(f =>
                f.IsImplicitlyDeclared && SymbolEqualityComparer.Default.Equals(f.AssociatedSymbol, property));

    public static bool HasDllImportAttribute(IMethodSymbol method) =>
        method.GetAttributes().Any(attr => string.Equals(
            attr.AttributeClass?.ToDisplayString(),
            "System.Runtime.InteropServices.DllImportAttribute",
            StringComparison.Ordinal));

    public static bool IsInternalCallMethod(IMethodSymbol method)
    {
        foreach (var attr in method.GetAttributes())
        {
            if (!string.Equals(
                    attr.AttributeClass?.ToDisplayString(),
                    "System.Runtime.CompilerServices.MethodImplAttribute",
                    StringComparison.Ordinal))
            {
                continue;
            }

            if (attr.ConstructorArguments.Length == 0)
                continue;

            var rawOptions = attr.ConstructorArguments[0].Value switch
            {
                int i => i,
                short s => s,
                _ => 0,
            };
            if ((rawOptions & (int)MethodImplOptions.InternalCall) != 0)
                return true;
        }

        return false;
    }

    public static bool IsInaccessibleExternalCall(
        CSharpCompilation compilation,
        INamedTypeSymbol? targetSymbol,
        string targetFullType,
        string typePart,
        string methodPart,
        string assembly,
        string candidateAssemblyName,
        out List<INamedTypeSymbol> resolvedSymbols)
    {
        resolvedSymbols = [];
        if (string.Equals(typePart, targetFullType, StringComparison.Ordinal) ||
            typePart.StartsWith(targetFullType + ".", StringComparison.Ordinal))
        {
            return false;
        }

        resolvedSymbols = ResolveTypeSymbols(compilation, typePart);
        var external = resolvedSymbols
            .Where(s => !string.Equals(s.ContainingAssembly?.Name, assembly, StringComparison.OrdinalIgnoreCase) &&
                        !string.Equals(s.ContainingAssembly?.Name, candidateAssemblyName, StringComparison.OrdinalIgnoreCase))
            .ToList();
        if (external.Count > 0 && external.Count == resolvedSymbols.Count)
        {
            return !external.Any(ext =>
                IsPubliclyAccessibleType(ext) &&
                HasAccessibleMethod(ext, targetSymbol, methodPart));
        }

        return false;
    }

    public static bool IsInaccessibleExternalCall(
        CSharpCompilation compilation,
        INamedTypeSymbol? targetSymbol,
        string targetFullType,
        string typePart,
        string methodPart,
        string assembly,
        string candidateAssemblyName) =>
        IsInaccessibleExternalCall(
            compilation, targetSymbol, targetFullType, typePart, methodPart, assembly, candidateAssemblyName, out _);

    public static string NormalizeShadowedTypeFull(
        INamedTypeSymbol type,
        string shadowedFullName,
        string strippedTarget)
    {
        var raw = FormatDotFullName(type);
        if (!string.IsNullOrEmpty(shadowedFullName))
        {
            if (string.Equals(raw, shadowedFullName, StringComparison.Ordinal))
                return strippedTarget;
            if (raw.StartsWith(shadowedFullName + ".", StringComparison.Ordinal))
                return strippedTarget + raw[shadowedFullName.Length..];
        }

        return raw;
    }

    public static void CollectTypeTree(
        INamedTypeSymbol root,
        string shadowedFullName,
        string strippedTarget,
        Dictionary<string, INamedTypeSymbol> map)
    {
        var full = NormalizeShadowedTypeFull(root, shadowedFullName, strippedTarget);
        map[full] = root;
        foreach (var nested in root.GetTypeMembers())
            CollectTypeTree(nested, shadowedFullName, strippedTarget, map);
    }

    public static List<INamedTypeSymbol> ResolveTypeSymbols(CSharpCompilation compilation, string typePart)
    {
        if (string.IsNullOrEmpty(typePart))
            return [];

        var current = new List<INamespaceOrTypeSymbol> { compilation.GlobalNamespace, };
        foreach (var segment in typePart.Split('.'))
        {
            if (segment.Length == 0)
                return [];

            var next = new List<INamespaceOrTypeSymbol>();
            foreach (var container in current)
            {
                foreach (var member in container.GetMembers(segment))
                {
                    if (member is INamespaceSymbol or INamedTypeSymbol)
                        next.Add((INamespaceOrTypeSymbol)member);
                }
            }

            if (next.Count == 0)
                return [];
            current = next;
        }

        return current.OfType<INamedTypeSymbol>().ToList();
    }

    public static bool IsPubliclyAccessibleType(INamedTypeSymbol type)
    {
        for (var current = type; current is not null; current = current.ContainingType)
        {
            if (current.DeclaredAccessibility != Accessibility.Public)
                return false;
        }

        return true;
    }

    public static bool HasAccessibleMethod(
        INamedTypeSymbol extSymbol,
        INamedTypeSymbol? targetSymbol,
        string methodPart)
    {
        var canAccessProtected = DerivesFrom(targetSymbol, extSymbol);
        for (var current = extSymbol; current is not null; current = current.BaseType)
        {
            foreach (var m in current.GetMembers(methodPart).OfType<IMethodSymbol>())
            {
                if (m.DeclaredAccessibility == Accessibility.Public ||
                    (canAccessProtected && m.DeclaredAccessibility is Accessibility.Protected
                        or Accessibility.ProtectedOrInternal))
                {
                    return true;
                }
            }
        }

        return false;
    }

    public static IEnumerable<(MemberDeclarationSyntax Declaration, string Namespace, string Name, TypeParameterListSyntax? TypeParameters)>
        EnumerateTopLevelTypeDeclarations(SyntaxNode root)
    {
        foreach (var node in root.DescendantNodes())
        {
            if (node is not (BaseTypeDeclarationSyntax or DelegateDeclarationSyntax))
                continue;
            if (node.Parent is not (CompilationUnitSyntax or BaseNamespaceDeclarationSyntax))
                continue;

            var (name, typeParams) = node switch
            {
                TypeDeclarationSyntax td => (td.Identifier.ValueText, td.TypeParameterList),
                DelegateDeclarationSyntax dd => (dd.Identifier.ValueText, dd.TypeParameterList),
                BaseTypeDeclarationSyntax bt => (bt.Identifier.ValueText, null),
                _ => (string.Empty, (TypeParameterListSyntax?)null),
            };

            if (string.IsNullOrEmpty(name))
                continue;

            var nsParts = new Stack<string>();
            for (var parent = node.Parent; parent is not null; parent = parent.Parent)
            {
                if (parent is BaseNamespaceDeclarationSyntax nsDecl)
                    nsParts.Push(nsDecl.Name.ToString());
            }

            yield return ((MemberDeclarationSyntax)node, string.Join('.', nsParts), name, typeParams);
        }
    }

    public static bool DerivesFrom(INamedTypeSymbol? derived, INamedTypeSymbol baseType)
    {
        for (var current = derived; current is not null; current = current.BaseType)
        {
            if (SymbolEqualityComparer.Default.Equals(current.OriginalDefinition, baseType.OriginalDefinition))
                return true;
        }

        return false;
    }
}
