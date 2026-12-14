using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Sfm.Tools.Services.Roslyn;

namespace Sfm.Tools.Commands.Polish;

internal sealed record SymbolDecl(
    ISymbol Symbol,
    SyntaxToken DeclToken,
    SyntaxNode DeclNode,
    (string TypeName, string MethodName, string[] ParameterTypes) Owner,
    int Line);

internal static class PlanTargetResolver
{
    public static Dictionary<string, string> CollectForbiddenMemberNames(SyntaxNode root, SemanticModel model)
    {
        var map = new Dictionary<string, string>(StringComparer.Ordinal);

        foreach (var node in root.DescendantNodes())
        {
            switch (node)
            {
                case VariableDeclaratorSyntax v when v.Parent?.Parent is FieldDeclarationSyntax or EventFieldDeclarationSyntax:
                    if (model.GetDeclaredSymbol(v) is { } fSym)
                        map.TryAdd(fSym.Name, fSym is IEventSymbol ? "event" : "field");
                    break;
                case PropertyDeclarationSyntax prop:
                    map.TryAdd(prop.Identifier.ValueText, "property");
                    break;
                case MethodDeclarationSyntax method:
                    map.TryAdd(method.Identifier.ValueText, "method");
                    break;
                case BaseTypeDeclarationSyntax type:
                    map.TryAdd(type.Identifier.ValueText, "type");
                    break;
                case EnumMemberDeclarationSyntax enumMember:
                    map.TryAdd(enumMember.Identifier.ValueText, "enum member");
                    break;
                case EventDeclarationSyntax evt:
                    map.TryAdd(evt.Identifier.ValueText, "event");
                    break;
            }
        }

        return map;
    }

    public static List<SymbolDecl> ResolveRenameMatches(
        RenameEntry entry,
        IReadOnlyList<RenameEntry> allRenames,
        List<SymbolDecl> declarations,
        HashSet<int> observedLineDeltas)
    {
        var matches = declarations.Where(d => MatchesRenameEntry(d, entry, enforceLine: true)).ToList();
        if (matches.Count == 0 && entry.Line.HasValue)
        {
            var lineFreeMatches = declarations
                .Where(d => MatchesRenameEntry(d, entry, enforceLine: false))
                .OrderBy(d => d.Line)
                .ToList();
            if (lineFreeMatches.Count == 1)
            {
                matches = lineFreeMatches;
                observedLineDeltas.Add(lineFreeMatches[0].Line - entry.Line.Value);
            }
            else if (lineFreeMatches.Count > 1)
            {
                var shifted = ResolveShiftedLineMatch(entry, allRenames, lineFreeMatches, observedLineDeltas);
                if (shifted is not null)
                {
                    matches = [shifted,];
                    observedLineDeltas.Add(shifted.Line - entry.Line.Value);
                }
            }
        }

        return matches;
    }

    public static SyntaxNode? ResolveCommentTarget(
        SyntaxNode root,
        SemanticModel model,
        CommentEntry comment,
        out string? error,
        IReadOnlyDictionary<ISymbol, string>? renamedSymbolNewName = null)
    {
        error = null;
        var kind = comment.Target.Trim().ToLowerInvariant();
        var targetName = (comment.Method ?? comment.Name ?? comment.Type ?? "").Trim();
        var typeFilter = comment.Type?.Trim();

        bool TypeMatches(INamedTypeSymbol? ts) =>
            string.IsNullOrEmpty(typeFilter) || MatchesTypeName(ts, typeFilter);

        bool SymbolNameMatches(ISymbol sym, string req) =>
            string.Equals(sym.Name, req, StringComparison.Ordinal) ||
            (renamedSymbolNewName is not null &&
             renamedSymbolNewName.TryGetValue(sym, out var newName) &&
             string.Equals(newName, req, StringComparison.Ordinal));

        var matches = kind switch
        {
            "type" => root.DescendantNodes()
                .Where(d => d is BaseTypeDeclarationSyntax or DelegateDeclarationSyntax)
                .Where(d =>
                {
                    if (model.GetDeclaredSymbol(d) is not INamedTypeSymbol ts)
                        return false;
                    var req = string.IsNullOrEmpty(comment.Name) ? (comment.Type ?? "") : comment.Name;
                    return MatchesTypeName(ts, req);
                })
                .ToList(),

            "method" => root.DescendantNodes()
                .Where(n => n is MethodDeclarationSyntax or ConstructorDeclarationSyntax)
                .Where(n =>
                {
                    if (model.GetDeclaredSymbol(n) is not IMethodSymbol ms)
                        return false;
                    if (!TypeMatches(ms.ContainingType))
                        return false;

                    var req = (comment.Method ?? comment.Name ?? "").Trim();
                    var nameOk = SymbolNameMatches(ms, req) ||
                                 (ms.MethodKind == MethodKind.Constructor &&
                                  string.Equals(ms.ContainingType?.Name, req, StringComparison.Ordinal));
                    if (!nameOk)
                        return false;

                    return comment.ParameterTypes is null || MatchesParameterTypes(comment.ParameterTypes, ms.Parameters);
                })
                .ToList(),

            "field" => root.DescendantNodes()
                .Where(n => n is FieldDeclarationSyntax or EnumMemberDeclarationSyntax)
                .Where(n =>
                {
                    var req = (comment.Name ?? "").Trim();
                    if (n is EnumMemberDeclarationSyntax emd)
                    {
                        return model.GetDeclaredSymbol(emd) is { } ems &&
                               TypeMatches(ems.ContainingType) &&
                               SymbolNameMatches(ems, req);
                    }

                    var fd = (FieldDeclarationSyntax)n;
                    foreach (var v in fd.Declaration.Variables)
                    {
                        if (model.GetDeclaredSymbol(v) is IFieldSymbol fs &&
                            TypeMatches(fs.ContainingType) &&
                            SymbolNameMatches(fs, req))
                        {
                            return true;
                        }
                    }

                    return false;
                })
                .ToList(),

            "property" => root.DescendantNodes()
                .OfType<PropertyDeclarationSyntax>()
                .Where(pd =>
                {
                    var req = (comment.Name ?? "").Trim();
                    return model.GetDeclaredSymbol(pd) is { } ps &&
                           TypeMatches(ps.ContainingType) &&
                           string.Equals(ps.Name, req, StringComparison.Ordinal);
                })
                .Cast<SyntaxNode>()
                .ToList(),

            _ => [],
        };

        if (kind is not ("type" or "method" or "field" or "property"))
        {
            error = $"Unsupported comment target kind '{comment.Target}'. Allowed: type, method, field, property.";
            return null;
        }

        if (matches.Count == 0)
        {
            error = $"Comment target not found: {kind} '{targetName}' (type='{typeFilter ?? "*"}').";
            return null;
        }

        if (matches.Count > 1)
        {
            error =
                $"Ambiguous comment target: {kind} '{targetName}' matched {matches.Count} declarations; specify 'type' or 'parameterTypes'.";
            return null;
        }

        return matches[0];
    }

    private static bool MatchesTypeName(INamedTypeSymbol? type, string requested, string? ownerTypeName = null)
    {
        if (ownerTypeName is not null && string.Equals(ownerTypeName, requested, StringComparison.Ordinal))
            return true;
        if (type is null)
            return false;

        return string.Equals(CodeInspector.FormatNestedTypeName(type), requested, StringComparison.Ordinal) ||
               string.Equals(type.Name, requested, StringComparison.Ordinal) ||
               string.Equals(RoslynReferenceLoader.FormatDotFullName(type), requested, StringComparison.Ordinal);
    }

    private static bool MatchesParameterTypes(
        IReadOnlyList<string> expectedTypes,
        ImmutableArray<IParameterSymbol> paramSymbols,
        string[]? minimalDisplayNames = null)
    {
        var count = minimalDisplayNames?.Length ?? paramSymbols.Length;
        if (expectedTypes.Count != count)
            return false;

        for (var i = 0; i < expectedTypes.Count; i++)
        {
            var expected = NormalizeTypeText(expectedTypes[i]);
            if (minimalDisplayNames is not null &&
                string.Equals(expected, NormalizeTypeText(minimalDisplayNames[i]), StringComparison.Ordinal))
            {
                continue;
            }

            if (!paramSymbols.IsDefault && i < paramSymbols.Length)
            {
                var paramType = paramSymbols[i].Type;
                var min = NormalizeTypeText(paramType.ToDisplayString(SymbolDisplayFormat.MinimallyQualifiedFormat));
                var full = NormalizeTypeText(paramType.ToDisplayString());
                var simple = NormalizeTypeText(paramType.Name);
                if (string.Equals(expected, min, StringComparison.Ordinal) ||
                    string.Equals(expected, full, StringComparison.Ordinal) ||
                    string.Equals(expected, simple, StringComparison.Ordinal))
                {
                    continue;
                }
            }

            return false;
        }

        return true;
    }

    private static bool MatchesRenameEntry(SymbolDecl decl, RenameEntry entry, bool enforceLine)
    {
        if (!string.Equals(decl.Symbol.Name, entry.Old, StringComparison.Ordinal))
            return false;

        if (!string.IsNullOrWhiteSpace(entry.Kind) &&
            !string.Equals(CodeInspector.GetSymbolKindName(decl.Symbol), entry.Kind.Trim(), StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (!string.IsNullOrWhiteSpace(entry.Type) &&
            !MatchesTypeName(decl.Symbol.ContainingType, entry.Type.Trim(), decl.Owner.TypeName))
        {
            return false;
        }

        if (decl.Symbol is IFieldSymbol)
        {
            if (!string.IsNullOrWhiteSpace(entry.Method))
                return false;
            if (entry.ParameterTypes is { Count: > 0 })
                return false;
        }
        else if (!string.IsNullOrWhiteSpace(entry.Method))
        {
            var reqMethod = entry.Method.Trim();
            var ownerMethod = decl.Owner.MethodName;
            var matchesMethod = string.Equals(ownerMethod, reqMethod, StringComparison.Ordinal);

            if (!matchesMethod && ownerMethod == ".ctor" && decl.Symbol.ContainingType is { } ct)
                matchesMethod = string.Equals(ct.Name, reqMethod, StringComparison.Ordinal);

            if (!matchesMethod && (ownerMethod.StartsWith("get_", StringComparison.Ordinal) ||
                                   ownerMethod.StartsWith("set_", StringComparison.Ordinal)))
            {
                var propName = ownerMethod[4..];
                var suffix = ownerMethod[..3];
                matchesMethod = string.Equals(propName, reqMethod, StringComparison.Ordinal) ||
                                string.Equals($"{propName}.{suffix}", reqMethod, StringComparison.Ordinal);
            }

            if (!matchesMethod)
                return false;
        }

        if (entry.ParameterTypes is not null && decl.Symbol is not IFieldSymbol)
        {
            var callable = decl.Symbol as IMethodSymbol ?? CodeInspector.GetEnclosingCallableOrMember(decl.Symbol);
            var paramSymbols = callable switch
            {
                IMethodSymbol m => m.Parameters,
                IPropertySymbol p => p.Parameters,
                _ => default,
            };

            if (!MatchesParameterTypes(entry.ParameterTypes, paramSymbols, decl.Owner.ParameterTypes))
                return false;
        }

        if (enforceLine && entry.Line.HasValue && decl.Line != entry.Line.Value)
            return false;

        return true;
    }

    private static SymbolDecl? ResolveShiftedLineMatch(
        RenameEntry entry,
        IReadOnlyList<RenameEntry> allRenames,
        List<SymbolDecl> orderedLineFreeMatches,
        HashSet<int> observedLineDeltas)
    {
        if (!entry.Line.HasValue)
            return null;

        // 1. Uniform shift across a group of entries matching the exact same (Old, Kind, Type, Method, ParameterTypes)
        var group = allRenames
            .Where(r => r.Line.HasValue &&
                        string.Equals(r.Old, entry.Old, StringComparison.Ordinal) &&
                        string.Equals(r.Kind ?? "", entry.Kind ?? "", StringComparison.OrdinalIgnoreCase) &&
                        string.Equals(r.Type ?? "", entry.Type ?? "", StringComparison.Ordinal) &&
                        string.Equals(r.Method ?? "", entry.Method ?? "", StringComparison.Ordinal) &&
                        ParameterTypesEqual(r.ParameterTypes, entry.ParameterTypes))
            .OrderBy(r => r.Line!.Value)
            .ToList();

        if (group.Count == orderedLineFreeMatches.Count)
        {
            var expectedDelta = orderedLineFreeMatches[0].Line - group[0].Line!.Value;
            var uniform = true;
            var myIdx = -1;
            for (var i = 0; i < group.Count; i++)
            {
                if (orderedLineFreeMatches[i].Line - group[i].Line!.Value != expectedDelta)
                {
                    uniform = false;
                    break;
                }

                if (ReferenceEquals(group[i], entry))
                    myIdx = i;
            }

            if (uniform && myIdx >= 0)
                return orderedLineFreeMatches[myIdx];
        }

        // 2. Single uniform file-level line delta already observed on earlier unambiguous renames in the same file
        if (observedLineDeltas.Count == 1)
        {
            var delta = observedLineDeltas.First();
            var targetLine = entry.Line.Value + delta;
            var byDelta = orderedLineFreeMatches.Where(d => d.Line == targetLine).ToList();
            if (byDelta.Count == 1)
                return byDelta[0];
        }

        return null;
    }

    private static bool ParameterTypesEqual(IReadOnlyList<string>? a, IReadOnlyList<string>? b)
    {
        if (a is null && b is null)
            return true;
        if (a is null || b is null || a.Count != b.Count)
            return false;
        for (var i = 0; i < a.Count; i++)
        {
            if (!string.Equals(NormalizeTypeText(a[i]), NormalizeTypeText(b[i]), StringComparison.Ordinal))
                return false;
        }

        return true;
    }

    private static string NormalizeTypeText(string text) =>
        string.Concat(text.Where(c => !char.IsWhiteSpace(c)));
}
