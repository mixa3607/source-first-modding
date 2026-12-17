using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Sfm.Tools.Services.Polish.Analysis;

public static class RenameEligibilityChecker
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
        CompilationReferenceIndex referenceIndex,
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

            if (PolishSymbolHelper.IsNonPrivateCallable(method) &&
                referenceIndex.IsParameterBlockedByNamedArgs(param))
            {
                return line.HasValue
                    ? $"Forbidden rename: parameter '{param.Name}' of '{ownerTypeName}.{method.Name}' " +
                      $"is referenced by a named argument call-site in {assemblyName}."
                    : $"parameter is referenced by a named argument call-site in {assemblyName}";
            }
        }
        else if (param.ContainingSymbol is IPropertySymbol &&
                 referenceIndex.IsParameterBlockedByNamedArgs(param))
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
            if (!PolishSymbolHelper.IsInsideNameof(nameNode, model))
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
            ? $"Forbidden rename: private {PolishSymbolHelper.GetSymbolKindName(symbol)} '{symbol.Name}' at line {line.Value}: {reason}."
            : reason;
}
