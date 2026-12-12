using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Sfm.Tools.Services.Roslyn;

namespace Sfm.Tools.Commands.Polish;

internal sealed record AuthorizedParameterRename(
    string ContainingTypeFullName,
    string MethodName,
    int ParameterCount,
    int ParameterOrdinal,
    string OldName,
    string NewName);

internal sealed record AuthorizedLiftedLocalRename(
    string EnclosingTypeFullName,
    string OldName,
    string NewName);

internal sealed class PlanApplicationOutput
{
    public bool Success => ValidationErrors.Count == 0;
    public List<string> ValidationErrors { get; } = [];
    public List<AppliedRenameInfo> AppliedRenames { get; } = [];
    public int AppliedComments { get; set; }
    public string? ModifiedSource { get; set; }
    public List<AuthorizedParameterRename> AuthorizedParameterRenames { get; } = [];
    public List<AuthorizedLiftedLocalRename> AuthorizedLiftedLocalRenames { get; } = [];
    public HashSet<string> TargetTypeFullNames { get; } = new(StringComparer.Ordinal);
}

internal static class PlanApplier
{
    private static readonly HashSet<string> ReservedContextualIdentifiers =
    [
        "var", "dynamic", "nameof", "nint", "nuint", "_",
    ];

    public static PlanApplicationOutput Apply(
        LoadedProject project,
        string targetPath,
        PolishPlan plan,
        bool forbidNonPrivateParameters = false,
        HashSet<IParameterSymbol>? precomputedNamedArgIndex = null)
    {
        var output = new PlanApplicationOutput();
        var fullTarget = Path.GetFullPath(targetPath);
        if (!project.TreesByFullPath.TryGetValue(fullTarget, out var targetTree))
        {
            output.ValidationErrors.Add($"Target file is not part of project '{project.ProjectPath}': {fullTarget}");
            return output;
        }

        var model = project.Compilation.GetSemanticModel(targetTree);
        var root = targetTree.GetRoot();

        foreach (var typeDecl in root.DescendantNodes().OfType<BaseTypeDeclarationSyntax>())
        {
            if (model.GetDeclaredSymbol(typeDecl) is { } ts)
                output.TargetTypeFullNames.Add(FormatMetadataFullName(ts));
        }

        var declarations = CodeInspector.EnumerateLocalAndParameterDeclarations(root, model)
            .Where(d => !d.Symbol.IsImplicitlyDeclared)
            .Select(d => new SymbolDecl(
                d.Symbol,
                d.IdentifierToken,
                d.IdentifierToken.Parent!,
                CodeInspector.DescribeOwner(d.Symbol),
                d.IdentifierToken.GetLocation().GetLineSpan().StartLinePosition.Line + 1))
            .ToList();

        var forbiddenMembers = CollectForbiddenMemberNames(root, model);
        var namedArgIndex = precomputedNamedArgIndex ?? CodeInspector.BuildNamedArgumentIndex(project.Compilation);

        // 1. Resolve all renames
        var resolvedRenames = new List<(RenameEntry Entry, SymbolDecl Decl)>();
        var seenSymbols = new HashSet<ISymbol>(SymbolEqualityComparer.Default);
        var observedLineDeltas = new HashSet<int>();

        foreach (var entry in plan.Renames)
        {
            if (string.IsNullOrWhiteSpace(entry.Old))
            {
                output.ValidationErrors.Add("Rename entry has empty 'old' identifier.");
                continue;
            }

            if (string.IsNullOrWhiteSpace(entry.New))
            {
                output.ValidationErrors.Add($"Rename entry for '{entry.Old}' has empty 'new' identifier.");
                continue;
            }

            if (string.Equals(entry.Old, entry.New, StringComparison.Ordinal))
            {
                output.ValidationErrors.Add($"No-op rename: '{entry.Old}' -> '{entry.New}'.");
                continue;
            }

            if (!IsValidTargetIdentifier(entry.New, out var idError))
            {
                output.ValidationErrors.Add($"Invalid target identifier '{entry.New}' for '{entry.Old}': {idError}");
                continue;
            }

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
                    var shifted = ResolveShiftedLineMatch(entry, plan.Renames, lineFreeMatches, observedLineDeltas);
                    if (shifted is not null)
                    {
                        matches = [shifted];
                        observedLineDeltas.Add(shifted.Line - entry.Line.Value);
                    }
                }
            }

            if (matches.Count == 0)
            {
                if (forbiddenMembers.TryGetValue(entry.Old, out var forbiddenKind))
                {
                    output.ValidationErrors.Add(
                        $"Forbidden rename: '{entry.Old}' is a {forbiddenKind}, not a local variable or parameter.");
                }
                else
                {
                    output.ValidationErrors.Add(
                        $"Could not find local/parameter '{entry.Old}' " +
                        $"(type='{entry.Type ?? "*"}', method='{entry.Method ?? "*"}', line={entry.Line?.ToString() ?? "*"}).");
                }

                continue;
            }

            if (matches.Count > 1)
            {
                var locs = string.Join(", ", matches.Select(m => $"{m.Owner.TypeName}.{m.Owner.MethodName}:L{m.Line}"));
                output.ValidationErrors.Add(
                    $"Ambiguous rename for '{entry.Old}' -> '{entry.New}': matched {matches.Count} declarations ({locs}). " +
                    "Specify 'type', 'method', 'parameterTypes', or 'line'.");
                continue;
            }

            var decl = matches[0];
            if (!seenSymbols.Add(decl.Symbol))
            {
                output.ValidationErrors.Add(
                    $"Duplicate rename targeting '{decl.Symbol.Name}' at line {decl.Line}.");
                continue;
            }

            if (decl.Symbol is IParameterSymbol param)
            {
                if (param.ContainingSymbol is IMethodSymbol method)
                {
                    if (method.MethodKind == MethodKind.DelegateInvoke)
                    {
                        output.ValidationErrors.Add(
                            $"Forbidden rename: parameter '{param.Name}' belongs to a delegate signature at line {decl.Line}.");
                        continue;
                    }

                    if (CodeInspector.IsNonPrivateCallable(method))
                    {
                        if (forbidNonPrivateParameters)
                        {
                            output.ValidationErrors.Add(
                                $"Forbidden rename: parameter '{param.Name}' belongs to non-private method '{method.Name}' at line {decl.Line}.");
                            continue;
                        }

                        if (CodeInspector.IsParameterBlockedByNamedArgs(param, namedArgIndex))
                        {
                            output.ValidationErrors.Add(
                                $"Forbidden rename: parameter '{param.Name}' of '{decl.Owner.TypeName}.{method.Name}' " +
                                "is referenced by a named argument call-site in Assembly-CSharp.");
                            continue;
                        }
                    }
                }
                else if (param.ContainingSymbol is IPropertySymbol &&
                         (forbidNonPrivateParameters || CodeInspector.IsParameterBlockedByNamedArgs(param, namedArgIndex)))
                {
                    output.ValidationErrors.Add(
                        $"Forbidden rename: indexer parameter '{param.Name}' at line {decl.Line} cannot be renamed safely.");
                    continue;
                }
            }

            if (string.Equals(entry.New, "value", StringComparison.Ordinal) &&
                CodeInspector.GetEnclosingCallableOrMember(decl.Symbol) is IMethodSymbol
                {
                    MethodKind: MethodKind.PropertySet or MethodKind.EventAdd or MethodKind.EventRemove,
                })
            {
                output.ValidationErrors.Add(
                    $"Cannot rename '{entry.Old}' to 'value' inside a setter/event accessor at line {decl.Line}.");
                continue;
            }

            resolvedRenames.Add((entry, decl));
        }

        // 2. Collect all tokens for each resolved symbol and validate collisions / shadowing / nameof / anonymous types
        var renamedSymbolNewName = new Dictionary<ISymbol, string>(SymbolEqualityComparer.Default);
        foreach (var (entry, decl) in resolvedRenames)
            renamedSymbolNewName[decl.Symbol] = entry.New;

        var tokenReplacements = new Dictionary<SyntaxToken, string>();
        var referencesBySymbol = CollectAllReferencesInFile(root, model, renamedSymbolNewName.Keys);

        ValidateScopeCollisions(declarations, renamedSymbolNewName, output.ValidationErrors);

        foreach (var (entry, decl) in resolvedRenames)
        {
            var refs = referencesBySymbol.TryGetValue(decl.Symbol, out var r) ? r : [];
            var scopeRoot = FindScopeNode(decl.DeclNode);

            foreach (var idNode in refs)
            {
                if (IsInsideNameof(idNode, model))
                {
                    var line = idNode.GetLocation().GetLineSpan().StartLinePosition.Line + 1;
                    output.ValidationErrors.Add(
                        $"Cannot rename '{entry.Old}' to '{entry.New}': used inside nameof(...) at line {line}.");
                }

                if (idNode.Parent is AnonymousObjectMemberDeclaratorSyntax { NameEquals: null, })
                {
                    var line = idNode.GetLocation().GetLineSpan().StartLinePosition.Line + 1;
                    output.ValidationErrors.Add(
                        $"Cannot rename '{entry.Old}' to '{entry.New}': used as unnamed anonymous-type member at line {line}.");
                }
            }

            ValidateNoShadowingInScope(scopeRoot, decl, entry.New, model, renamedSymbolNewName, output.ValidationErrors);

            tokenReplacements[decl.DeclToken] = entry.New;
            foreach (var idNode in refs)
                tokenReplacements[idNode.Identifier] = entry.New;

            var containingType = decl.Symbol.ContainingType;
            var containingTypeFull = containingType is not null ? FormatMetadataFullName(containingType) : "";

            int? paramOrdinal = null;
            if (decl.Symbol is IParameterSymbol p && p.ContainingSymbol is IMethodSymbol pm)
            {
                paramOrdinal = p.Ordinal;
                var ownerType = pm.ContainingType is not null ? FormatMetadataFullName(pm.ContainingType) : containingTypeFull;
                output.AuthorizedParameterRenames.Add(new AuthorizedParameterRename(
                    ContainingTypeFullName: ownerType,
                    MethodName: pm.MetadataName,
                    ParameterCount: pm.Parameters.Length,
                    ParameterOrdinal: p.Ordinal,
                    OldName: entry.Old,
                    NewName: entry.New));
            }

            if (!string.IsNullOrEmpty(containingTypeFull))
            {
                output.AuthorizedLiftedLocalRenames.Add(new AuthorizedLiftedLocalRename(
                    EnclosingTypeFullName: containingTypeFull,
                    OldName: entry.Old,
                    NewName: entry.New));
            }

            output.AppliedRenames.Add(new AppliedRenameInfo(
                ContainingTypeFullName: containingTypeFull,
                MethodName: decl.Owner.MethodName,
                ParameterTypes: decl.Owner.ParameterTypes,
                Kind: decl.Symbol is ILocalSymbol ? "local" : "parameter",
                OldName: entry.Old,
                NewName: entry.New,
                DeclarationLine: decl.Line,
                TokenCount: 1 + refs.Count,
                ParameterOrdinal: paramOrdinal));
        }

        // 3. Validate comments
        var resolvedComments = new List<(SyntaxNode TargetNode, string Summary)>();
        var commentedNodes = new HashSet<SyntaxNode>();
        foreach (var comment in plan.Comments)
        {
            if (string.IsNullOrWhiteSpace(comment.Summary))
            {
                output.ValidationErrors.Add("Comment entry has empty 'summary'.");
                continue;
            }

            var targetNode = ResolveCommentTarget(root, model, comment, out var commentError);
            if (targetNode is null)
            {
                output.ValidationErrors.Add(commentError!);
                continue;
            }

            if (!commentedNodes.Add(targetNode))
            {
                output.ValidationErrors.Add(
                    $"Duplicate comment entry for '{comment.Target}' '{comment.Method ?? comment.Name ?? comment.Type}'.");
                continue;
            }

            resolvedComments.Add((targetNode, comment.Summary.Trim()));
        }

        if (output.ValidationErrors.Count > 0)
            return output;

        // 4. Rewrite syntax tree
        var commentMap = new Dictionary<SyntaxAnnotation, string>();
        var workingRoot = root;
        if (resolvedComments.Count > 0)
        {
            var nodeToAnnotation = new Dictionary<SyntaxNode, SyntaxAnnotation>();
            foreach (var (node, summary) in resolvedComments)
            {
                var ann = new SyntaxAnnotation("Sfm.Polish.Comment");
                nodeToAnnotation[node] = ann;
                commentMap[ann] = summary;
            }

            workingRoot = workingRoot.ReplaceNodes(
                nodeToAnnotation.Keys,
                (orig, rewritten) => rewritten.WithAdditionalAnnotations(nodeToAnnotation[orig]));
        }

        if (tokenReplacements.Count > 0)
        {
            var replacementBySpan = tokenReplacements.ToDictionary(
                kvp => kvp.Key.Span,
                kvp => kvp.Value);

            var targetTokens = workingRoot.DescendantTokens()
                .Where(t => replacementBySpan.ContainsKey(t.Span))
                .ToList();

            workingRoot = workingRoot.ReplaceTokens(
                targetTokens,
                (orig, _) =>
                {
                    var newName = replacementBySpan[orig.Span];
                    return SyntaxFactory.Identifier(orig.LeadingTrivia, newName, orig.TrailingTrivia);
                });
        }

        if (commentMap.Count > 0)
        {
            var newline = DetectNewLine(root.ToFullString());
            var annotatedNodes = workingRoot.GetAnnotatedNodes("Sfm.Polish.Comment").ToList();
            workingRoot = workingRoot.ReplaceNodes(
                annotatedNodes,
                (_, rewritten) =>
                {
                    var ann = rewritten.GetAnnotations("Sfm.Polish.Comment").First();
                    var summary = commentMap[ann];
                    return ApplyXmlDocComment(rewritten, summary, newline).WithoutAnnotations("Sfm.Polish.Comment");
                });
            output.AppliedComments = annotatedNodes.Count;
        }

        output.ModifiedSource = workingRoot.ToFullString();
        return output;
    }

    private sealed record SymbolDecl(
        ISymbol Symbol,
        SyntaxToken DeclToken,
        SyntaxNode DeclNode,
        (string TypeName, string MethodName, string[] ParameterTypes) Owner,
        int Line);

    private static Dictionary<string, string> CollectForbiddenMemberNames(SyntaxNode root, SemanticModel model)
    {
        var map = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var node in root.DescendantNodes())
        {
            switch (node)
            {
                case BaseTypeDeclarationSyntax td when model.GetDeclaredSymbol(td) is { } ts:
                    map.TryAdd(ts.Name, "type");
                    break;
                case MethodDeclarationSyntax md when model.GetDeclaredSymbol(md) is { } ms:
                    map.TryAdd(ms.Name, "method");
                    break;
                case FieldDeclarationSyntax fd:
                    foreach (var v in fd.Declaration.Variables)
                        map.TryAdd(v.Identifier.ValueText, "field");
                    break;
                case EnumMemberDeclarationSyntax emd:
                    map.TryAdd(emd.Identifier.ValueText, "enum member");
                    break;
                case PropertyDeclarationSyntax pd:
                    map.TryAdd(pd.Identifier.ValueText, "property");
                    break;
                case EventFieldDeclarationSyntax efd:
                    foreach (var v in efd.Declaration.Variables)
                        map.TryAdd(v.Identifier.ValueText, "event");
                    break;
                case EventDeclarationSyntax ed:
                    map.TryAdd(ed.Identifier.ValueText, "event");
                    break;
            }
        }

        return map;
    }

    private static bool MatchesRenameEntry(SymbolDecl decl, RenameEntry entry, bool enforceLine)
    {
        if (!string.Equals(decl.Symbol.Name, entry.Old, StringComparison.Ordinal))
            return false;

        if (!string.IsNullOrWhiteSpace(entry.Type))
        {
            var requested = entry.Type.Trim();
            var ct = decl.Symbol.ContainingType;
            var matchesType =
                string.Equals(decl.Owner.TypeName, requested, StringComparison.Ordinal) ||
                (ct is not null && string.Equals(ct.Name, requested, StringComparison.Ordinal)) ||
                (ct is not null && string.Equals(CodeInspector.FormatTypeDisplay(ct), requested, StringComparison.Ordinal));
            if (!matchesType)
                return false;
        }

        if (!string.IsNullOrWhiteSpace(entry.Method))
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

        if (entry.ParameterTypes is not null)
        {
            if (entry.ParameterTypes.Count != decl.Owner.ParameterTypes.Length)
                return false;

            var enclosingCallable = CodeInspector.GetEnclosingCallableOrMember(decl.Symbol);
            var paramSymbols = enclosingCallable switch
            {
                IMethodSymbol m => m.Parameters,
                IPropertySymbol p => p.Parameters,
                _ => default,
            };

            for (var i = 0; i < entry.ParameterTypes.Count; i++)
            {
                var expected = NormalizeTypeText(entry.ParameterTypes[i]);
                var actualMin = NormalizeTypeText(decl.Owner.ParameterTypes[i]);
                if (string.Equals(expected, actualMin, StringComparison.Ordinal))
                    continue;

                if (!paramSymbols.IsDefault && i < paramSymbols.Length)
                {
                    var full = NormalizeTypeText(paramSymbols[i].Type.ToDisplayString());
                    var simple = NormalizeTypeText(paramSymbols[i].Type.Name);
                    if (string.Equals(expected, full, StringComparison.Ordinal) ||
                        string.Equals(expected, simple, StringComparison.Ordinal))
                    {
                        continue;
                    }
                }

                return false;
            }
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

        // 1. Uniform shift across a group of entries matching the exact same (Old, Type, Method, ParameterTypes)
        var group = allRenames
            .Where(r => r.Line.HasValue &&
                        string.Equals(r.Old, entry.Old, StringComparison.Ordinal) &&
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

    private static bool IsValidTargetIdentifier(string name, out string error)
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

    private static Dictionary<ISymbol, List<IdentifierNameSyntax>> CollectAllReferencesInFile(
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

    private static void ValidateScopeCollisions(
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

    private static SyntaxNode? ResolveCommentTarget(
        SyntaxNode root,
        SemanticModel model,
        CommentEntry comment,
        out string? error)
    {
        error = null;
        var kind = comment.Target.Trim().ToLowerInvariant();
        var targetName = (comment.Method ?? comment.Name ?? comment.Type ?? "").Trim();
        var typeFilter = comment.Type?.Trim();

        bool TypeMatches(INamedTypeSymbol? ts)
        {
            if (string.IsNullOrEmpty(typeFilter))
                return true;
            if (ts is null)
                return false;
            return string.Equals(CodeInspector.FormatNestedTypeName(ts), typeFilter, StringComparison.Ordinal) ||
                   string.Equals(ts.Name, typeFilter, StringComparison.Ordinal) ||
                   string.Equals(CodeInspector.FormatTypeDisplay(ts), typeFilter, StringComparison.Ordinal);
        }

        var matches = kind switch
        {
            "type" => root.DescendantNodes()
                .OfType<BaseTypeDeclarationSyntax>()
                .Where(d =>
                {
                    if (model.GetDeclaredSymbol(d) is not { } ts)
                        return false;
                    var req = string.IsNullOrEmpty(comment.Name) ? (comment.Type ?? "") : comment.Name;
                    return string.Equals(ts.Name, req, StringComparison.Ordinal) ||
                           string.Equals(CodeInspector.FormatNestedTypeName(ts), req, StringComparison.Ordinal) ||
                           string.Equals(CodeInspector.FormatTypeDisplay(ts), req, StringComparison.Ordinal);
                })
                .Cast<SyntaxNode>()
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
                    var nameOk = string.Equals(ms.Name, req, StringComparison.Ordinal) ||
                                 (ms.MethodKind == MethodKind.Constructor &&
                                  string.Equals(ms.ContainingType?.Name, req, StringComparison.Ordinal));
                    if (!nameOk)
                        return false;

                    if (comment.ParameterTypes is not null)
                    {
                        if (comment.ParameterTypes.Count != ms.Parameters.Length)
                            return false;
                        for (var i = 0; i < ms.Parameters.Length; i++)
                        {
                            var expected = NormalizeTypeText(comment.ParameterTypes[i]);
                            var min = NormalizeTypeText(
                                ms.Parameters[i].Type.ToDisplayString(SymbolDisplayFormat.MinimallyQualifiedFormat));
                            var full = NormalizeTypeText(ms.Parameters[i].Type.ToDisplayString());
                            var simple = NormalizeTypeText(ms.Parameters[i].Type.Name);
                            if (!string.Equals(expected, min, StringComparison.Ordinal) &&
                                !string.Equals(expected, full, StringComparison.Ordinal) &&
                                !string.Equals(expected, simple, StringComparison.Ordinal))
                            {
                                return false;
                            }
                        }
                    }

                    return true;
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
                               string.Equals(ems.Name, req, StringComparison.Ordinal);
                    }

                    var fd = (FieldDeclarationSyntax)n;
                    foreach (var v in fd.Declaration.Variables)
                    {
                        if (model.GetDeclaredSymbol(v) is IFieldSymbol fs &&
                            TypeMatches(fs.ContainingType) &&
                            string.Equals(fs.Name, req, StringComparison.Ordinal))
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

    private static SyntaxNode ApplyXmlDocComment(SyntaxNode node, string summary, string newline)
    {
        var leading = node.GetLeadingTrivia();
        var indent = "";
        if (leading.Count > 0 && leading[^1].IsKind(SyntaxKind.WhitespaceTrivia))
            indent = leading[^1].ToFullString();

        var kept = new List<SyntaxTrivia>();
        for (var i = 0; i < leading.Count; i++)
        {
            var t = leading[i];
            if (t.IsKind(SyntaxKind.SingleLineDocumentationCommentTrivia) ||
                t.IsKind(SyntaxKind.MultiLineDocumentationCommentTrivia))
            {
                if (kept.Count > 0 && kept[^1].IsKind(SyntaxKind.WhitespaceTrivia))
                    kept.RemoveAt(kept.Count - 1);
                continue;
            }

            kept.Add(t);
        }

        var lines = summary
            .Replace("\r\n", "\n")
            .Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
            .Select(l => l.Replace("&", "&amp;").Replace("<", "&lt;").Replace(">", "&gt;"))
            .ToList();

        var docBuilder = new StringBuilder();
        if (lines.Count == 1)
        {
            docBuilder.Append(indent).Append("/// <summary>").Append(lines[0]).Append("</summary>").Append(newline);
        }
        else
        {
            docBuilder.Append(indent).Append("/// <summary>").Append(newline);
            foreach (var line in lines)
                docBuilder.Append(indent).Append("/// ").Append(line).Append(newline);
            docBuilder.Append(indent).Append("/// </summary>").Append(newline);
        }

        var docTrivia = SyntaxFactory.ParseLeadingTrivia(docBuilder.ToString());

        var insertIndex = kept.Count;
        if (insertIndex > 0 && kept[insertIndex - 1].IsKind(SyntaxKind.WhitespaceTrivia))
            insertIndex--;

        kept.InsertRange(insertIndex, docTrivia);
        return node.WithLeadingTrivia(SyntaxFactory.TriviaList(kept));
    }

    private static string DetectNewLine(string text) =>
        text.Contains("\r\n", StringComparison.Ordinal) ? "\r\n" : "\n";

    public static string FormatMetadataFullName(INamedTypeSymbol type) =>
        RoslynReferenceLoader.FormatMetadataFullName(type);
}
