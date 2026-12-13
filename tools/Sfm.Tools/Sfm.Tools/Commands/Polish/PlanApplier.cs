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

internal sealed record AuthorizedPrivateMemberRename(
    string ContainingTypeFullName,
    string Kind,
    string OldName,
    string NewName,
    int? ParameterCount,
    int? GenericArity);

internal sealed class PlanApplicationOutput
{
    public bool Success => ValidationErrors.Count == 0;
    public List<string> ValidationErrors { get; } = [];
    public List<AppliedRenameInfo> AppliedRenames { get; } = [];
    public int AppliedComments { get; set; }
    public string? ModifiedSource { get; set; }
    public List<AuthorizedParameterRename> AuthorizedParameterRenames { get; } = [];
    public List<AuthorizedLiftedLocalRename> AuthorizedLiftedLocalRenames { get; } = [];
    public List<AuthorizedPrivateMemberRename> AuthorizedPrivateMemberRenames { get; } = [];
    public HashSet<string> TargetTypeFullNames { get; } = new(StringComparer.Ordinal);
}

internal static class PlanApplier
{
    public static PlanApplicationOutput Apply(
        LoadedProject project,
        string targetPath,
        PolishPlan plan,
        bool forbidNonPrivateParameters = false,
        HashSet<IParameterSymbol>? precomputedNamedArgIndex = null,
        bool renameObfuscatedPrivateMembers = false,
        HashSet<string>? precomputedStringLiterals = null)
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
        var assemblyName = project.Compilation.AssemblyName ?? "the target assembly";

        foreach (var typeDecl in root.DescendantNodes().OfType<BaseTypeDeclarationSyntax>())
        {
            if (model.GetDeclaredSymbol(typeDecl) is { } ts)
                output.TargetTypeFullNames.Add(RoslynReferenceLoader.FormatMetadataFullName(ts));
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

        HashSet<string>? stringLiterals = null;
        if (renameObfuscatedPrivateMembers)
        {
            stringLiterals = precomputedStringLiterals ?? CodeInspector.BuildStringLiteralIndex(project.Compilation);
            declarations.AddRange(CodeInspector.EnumeratePrivateMemberDeclarations(root, model)
                .Select(d => new SymbolDecl(
                    d.Symbol,
                    d.IdentifierToken,
                    d.IdentifierToken.Parent!,
                    CodeInspector.DescribeOwner(d.Symbol),
                    d.IdentifierToken.GetLocation().GetLineSpan().StartLinePosition.Line + 1)));
        }

        var forbiddenMembers = PlanTargetResolver.CollectForbiddenMemberNames(root, model);
        var namedArgIndex = precomputedNamedArgIndex ?? CodeInspector.BuildNamedArgumentIndex(project.Compilation);

        var resolvedRenames = ResolveRenames(
            plan.Renames,
            declarations,
            forbiddenMembers,
            namedArgIndex,
            forbidNonPrivateParameters,
            assemblyName,
            targetTree,
            root,
            model,
            renameObfuscatedPrivateMembers,
            stringLiterals,
            output.ValidationErrors);

        var (tokenReplacements, renamedSymbolNewName) = CollectValidatedTokenReplacements(
            root,
            model,
            declarations,
            resolvedRenames,
            output);

        var resolvedComments = ResolveComments(root, model, plan.Comments, renamedSymbolNewName, output.ValidationErrors);

        if (output.ValidationErrors.Count > 0)
            return output;

        var (modifiedSource, appliedComments) = PolishSyntaxRewriter.Rewrite(root, tokenReplacements, resolvedComments);
        output.ModifiedSource = modifiedSource;
        output.AppliedComments = appliedComments;
        return output;
    }

    private static List<(RenameEntry Entry, SymbolDecl Decl)> ResolveRenames(
        List<RenameEntry> renameEntries,
        List<SymbolDecl> declarations,
        Dictionary<string, string> forbiddenMembers,
        HashSet<IParameterSymbol> namedArgIndex,
        bool forbidNonPrivateParameters,
        string assemblyName,
        SyntaxTree targetTree,
        SyntaxNode root,
        SemanticModel model,
        bool renameObfuscatedPrivateMembers,
        HashSet<string>? stringLiterals,
        List<string> validationErrors)
    {
        var resolvedRenames = new List<(RenameEntry Entry, SymbolDecl Decl)>();
        var seenSymbols = new HashSet<ISymbol>(SymbolEqualityComparer.Default);
        var observedLineDeltas = new HashSet<int>();

        foreach (var entry in renameEntries)
        {
            if (string.IsNullOrWhiteSpace(entry.Old))
            {
                validationErrors.Add("Rename entry has empty 'old' identifier.");
                continue;
            }

            if (string.IsNullOrWhiteSpace(entry.New))
            {
                validationErrors.Add($"Rename entry for '{entry.Old}' has empty 'new' identifier.");
                continue;
            }

            if (string.Equals(entry.Old, entry.New, StringComparison.Ordinal))
            {
                validationErrors.Add($"No-op rename: '{entry.Old}' -> '{entry.New}'.");
                continue;
            }

            if (!RenameSafetyValidator.IsValidTargetIdentifier(entry.New, out var idError))
            {
                validationErrors.Add($"Invalid target identifier '{entry.New}' for '{entry.Old}': {idError}");
                continue;
            }

            var matches = PlanTargetResolver.ResolveRenameMatches(entry, renameEntries, declarations, observedLineDeltas);
            if (matches.Count == 0)
            {
                if (forbiddenMembers.TryGetValue(entry.Old, out var forbiddenKind))
                {
                    validationErrors.Add(
                        $"Forbidden rename: '{entry.Old}' is a {forbiddenKind}, not a local variable or parameter.");
                }
                else
                {
                    validationErrors.Add(
                        $"Could not find renameable symbol '{entry.Old}' " +
                        $"(kind='{entry.Kind ?? "*"}', type='{entry.Type ?? "*"}', method='{entry.Method ?? "*"}', line={entry.Line?.ToString() ?? "*"}).");
                }

                continue;
            }

            if (matches.Count > 1)
            {
                var locs = string.Join(", ", matches.Select(m =>
                    $"{CodeInspector.GetSymbolKindName(m.Symbol)} {m.Owner.TypeName}.{m.Owner.MethodName}:L{m.Line}"));
                validationErrors.Add(
                    $"Ambiguous rename for '{entry.Old}' -> '{entry.New}': matched {matches.Count} declarations ({locs}). " +
                    "Specify 'kind', 'type', 'method', 'parameterTypes', or 'line'.");
                continue;
            }

            var decl = matches[0];
            if (!seenSymbols.Add(decl.Symbol))
            {
                validationErrors.Add($"Duplicate rename targeting '{decl.Symbol.Name}' at line {decl.Line}.");
                continue;
            }

            if (decl.Symbol is IParameterSymbol param)
            {
                var disallowReason = RenameSafetyValidator.GetParameterRenameDisallowReason(
                    param,
                    namedArgIndex,
                    forbidNonPrivateParameters,
                    assemblyName,
                    decl.Owner.TypeName,
                    decl.Line);
                if (disallowReason is not null)
                {
                    validationErrors.Add(disallowReason);
                    continue;
                }
            }
            else if (decl.Symbol is IFieldSymbol or IMethodSymbol)
            {
                if (!renameObfuscatedPrivateMembers || stringLiterals is null)
                {
                    validationErrors.Add(
                        $"Forbidden rename: '{entry.Old}' is a {CodeInspector.GetSymbolKindName(decl.Symbol)}, not a local variable or parameter.");
                    continue;
                }

                var disallowReason = RenameSafetyValidator.GetPrivateMemberRenameDisallowReason(
                    decl.Symbol,
                    targetTree,
                    root,
                    model,
                    stringLiterals,
                    decl.Line);
                if (disallowReason is not null)
                {
                    validationErrors.Add(disallowReason);
                    continue;
                }
            }

            if (decl.Symbol is ILocalSymbol or IParameterSymbol &&
                string.Equals(entry.New, "value", StringComparison.Ordinal) &&
                CodeInspector.GetEnclosingCallableOrMember(decl.Symbol) is IMethodSymbol
                {
                    MethodKind: MethodKind.PropertySet or MethodKind.EventAdd or MethodKind.EventRemove,
                })
            {
                validationErrors.Add(
                    $"Cannot rename '{entry.Old}' to 'value' inside a setter/event accessor at line {decl.Line}.");
                continue;
            }

            resolvedRenames.Add((entry, decl));
        }

        return resolvedRenames;
    }

    private static (Dictionary<SyntaxToken, string> TokenReplacements, Dictionary<ISymbol, string> RenamedSymbolNewName)
        CollectValidatedTokenReplacements(
            SyntaxNode root,
            SemanticModel model,
            List<SymbolDecl> declarations,
            List<(RenameEntry Entry, SymbolDecl Decl)> resolvedRenames,
            PlanApplicationOutput output)
    {
        var renamedSymbolNewName = new Dictionary<ISymbol, string>(SymbolEqualityComparer.Default);
        foreach (var (entry, decl) in resolvedRenames)
            renamedSymbolNewName[decl.Symbol] = entry.New;

        var tokenReplacements = new Dictionary<SyntaxToken, string>();
        var referencesBySymbol = RenameSafetyValidator.CollectAllReferencesInFile(root, model, renamedSymbolNewName.Keys);

        RenameSafetyValidator.ValidateScopeCollisions(declarations, renamedSymbolNewName, output.ValidationErrors);
        RenameSafetyValidator.ValidatePrivateMemberCollisions(resolvedRenames, renamedSymbolNewName, output.ValidationErrors);

        foreach (var (entry, decl) in resolvedRenames)
        {
            var refs = referencesBySymbol.TryGetValue(decl.Symbol, out var r) ? r : [];
            RenameSafetyValidator.ValidateReferencesAndShadowing(
                decl, entry, refs, declarations, model, renamedSymbolNewName, output.ValidationErrors);

            tokenReplacements[decl.DeclToken] = entry.New;
            foreach (var idNode in refs)
                tokenReplacements[idNode.Identifier] = entry.New;

            var containingType = decl.Symbol.ContainingType;
            var containingTypeFull = containingType is not null
                ? RoslynReferenceLoader.FormatMetadataFullName(containingType)
                : "";

            int? paramOrdinal = null;
            if (decl.Symbol is IParameterSymbol p && p.ContainingSymbol is IMethodSymbol pm)
            {
                paramOrdinal = p.Ordinal;
                var ownerType = pm.ContainingType is not null
                    ? RoslynReferenceLoader.FormatMetadataFullName(pm.ContainingType)
                    : containingTypeFull;
                output.AuthorizedParameterRenames.Add(new AuthorizedParameterRename(
                    ContainingTypeFullName: ownerType,
                    MethodName: pm.MetadataName,
                    ParameterCount: pm.Parameters.Length,
                    ParameterOrdinal: p.Ordinal,
                    OldName: entry.Old,
                    NewName: entry.New));
            }
            else if (decl.Symbol is IFieldSymbol && !string.IsNullOrEmpty(containingTypeFull))
            {
                output.AuthorizedPrivateMemberRenames.Add(new AuthorizedPrivateMemberRename(
                    ContainingTypeFullName: containingTypeFull,
                    Kind: "field",
                    OldName: entry.Old,
                    NewName: entry.New,
                    ParameterCount: null,
                    GenericArity: null));
            }
            else if (decl.Symbol is IMethodSymbol rm && !string.IsNullOrEmpty(containingTypeFull))
            {
                output.AuthorizedPrivateMemberRenames.Add(new AuthorizedPrivateMemberRename(
                    ContainingTypeFullName: containingTypeFull,
                    Kind: "method",
                    OldName: entry.Old,
                    NewName: entry.New,
                    ParameterCount: rm.Parameters.Length,
                    GenericArity: rm.TypeParameters.Length));
            }

            if (decl.Symbol is ILocalSymbol or IParameterSymbol && !string.IsNullOrEmpty(containingTypeFull))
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
                Kind: CodeInspector.GetSymbolKindName(decl.Symbol),
                OldName: entry.Old,
                NewName: entry.New,
                DeclarationLine: decl.Line,
                TokenCount: 1 + refs.Count,
                ParameterOrdinal: paramOrdinal));
        }

        return (tokenReplacements, renamedSymbolNewName);
    }

    private static List<(SyntaxNode TargetNode, string Summary)> ResolveComments(
        SyntaxNode root,
        SemanticModel model,
        List<CommentEntry> comments,
        IReadOnlyDictionary<ISymbol, string> renamedSymbolNewName,
        List<string> validationErrors)
    {
        var resolvedComments = new List<(SyntaxNode TargetNode, string Summary)>();
        var commentedNodes = new HashSet<SyntaxNode>();

        foreach (var comment in comments)
        {
            if (string.IsNullOrWhiteSpace(comment.Summary))
            {
                validationErrors.Add("Comment entry has empty 'summary'.");
                continue;
            }

            var targetNode = PlanTargetResolver.ResolveCommentTarget(
                root, model, comment, out var commentError, renamedSymbolNewName);
            if (targetNode is null)
            {
                validationErrors.Add(commentError!);
                continue;
            }

            if (!commentedNodes.Add(targetNode))
            {
                validationErrors.Add(
                    $"Duplicate comment entry for '{comment.Target}' '{comment.Method ?? comment.Name ?? comment.Type}'.");
                continue;
            }

            resolvedComments.Add((targetNode, comment.Summary.Trim()));
        }

        return resolvedComments;
    }
}
