using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

namespace Sfm.Tools.Services.Roslyn;

public static class RoslynSymbolHelper
{
    public static string NormalizeShadowedTypeFull(
        INamedTypeSymbol type,
        string shadowedFullName,
        string strippedTarget)
    {
        var raw = RoslynReferenceLoader.FormatDotFullName(type);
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
