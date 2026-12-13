using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Sfm.Tools.Commands.Lower;

internal interface ISyntaxLoweringPass
{
    LanguageVersion IntroducedIn { get; }

    CompilationUnitSyntax Apply(CompilationUnitSyntax root, Dictionary<string, int> stats);
}

internal sealed class FieldKeywordAutoPropertyPass : ISyntaxLoweringPass
{
    public LanguageVersion IntroducedIn => LanguageVersion.CSharp14;

    public CompilationUnitSyntax Apply(CompilationUnitSyntax root, Dictionary<string, int> stats) =>
        (CompilationUnitSyntax)new Rewriter(stats).Visit(root);

    private sealed class Rewriter(Dictionary<string, int> stats) : CSharpSyntaxRewriter
    {
        private readonly Dictionary<string, int> _stats = stats;

        private void Bump(string key) => _stats[key] = _stats.TryGetValue(key, out var c) ? c + 1 : 1;

        public override SyntaxNode VisitPropertyDeclaration(PropertyDeclarationSyntax node)
        {
            var visited = (PropertyDeclarationSyntax)base.VisitPropertyDeclaration(node)!;
            if (visited.AccessorList is null) return visited;

            var usesFieldKeyword = visited.AccessorList.DescendantNodes()
                .OfType<FieldExpressionSyntax>()
                .Any();
            if (!usesFieldKeyword) return visited;

            var accessors = visited.AccessorList.Accessors;
            var allTrivial = true;
            foreach (var acc in accessors)
            {
                if (acc.Body is null && acc.ExpressionBody is null) continue;
                if (acc.IsKind(SyntaxKind.GetAccessorDeclaration))
                {
                    if (!IsTrivialFieldGetter(acc))
                    {
                        allTrivial = false;
                        break;
                    }
                }
                else if (acc.IsKind(SyntaxKind.SetAccessorDeclaration) || acc.IsKind(SyntaxKind.InitAccessorDeclaration))
                {
                    if (!IsTrivialFieldSetter(acc))
                    {
                        allTrivial = false;
                        break;
                    }
                }
                else
                {
                    allTrivial = false;
                    break;
                }
            }

            if (allTrivial)
            {
                Bump("csharp14-field-autoprop");
                var newAccessors = accessors.Select(acc =>
                    SyntaxFactory.AccessorDeclaration(
                        acc.Kind(),
                        acc.AttributeLists,
                        acc.Modifiers,
                        acc.Keyword.WithLeadingTrivia(SyntaxFactory.TriviaList())
                            .WithTrailingTrivia(SyntaxFactory.TriviaList()),
                        null,
                        null,
                        SyntaxFactory.Token(SyntaxKind.SemicolonToken))
                    .WithLeadingTrivia(SyntaxFactory.Space));

                var accessorList = SyntaxFactory.AccessorList(
                    SyntaxFactory.Token(SyntaxFactory.TriviaList(SyntaxFactory.Space), SyntaxKind.OpenBraceToken, SyntaxFactory.TriviaList()),
                    SyntaxFactory.List(newAccessors),
                    SyntaxFactory.Token(SyntaxFactory.TriviaList(SyntaxFactory.Space), SyntaxKind.CloseBraceToken, visited.AccessorList.CloseBraceToken.TrailingTrivia));

                return visited
                    .WithIdentifier(visited.Identifier.WithTrailingTrivia(SyntaxFactory.TriviaList()))
                    .WithAccessorList(accessorList);
            }

            Bump("csharp14-field-nontrivial-UNHANDLED");
            return visited;
        }

        private static bool IsTrivialFieldGetter(AccessorDeclarationSyntax acc)
        {
            if (acc.ExpressionBody is { Expression: FieldExpressionSyntax }) return true;
            return acc.Body is { Statements.Count: 1 } &&
                   acc.Body.Statements[0] is ReturnStatementSyntax { Expression: FieldExpressionSyntax };
        }

        private static bool IsTrivialFieldSetter(AccessorDeclarationSyntax acc)
        {
            static bool IsFieldAssignValue(ExpressionSyntax expr) =>
                expr is AssignmentExpressionSyntax
                {
                    RawKind: (int)SyntaxKind.SimpleAssignmentExpression,
                    Left: FieldExpressionSyntax,
                    Right: IdentifierNameSyntax { Identifier.ValueText: "value" }
                };

            if (acc.ExpressionBody is { Expression: var exprBody } && IsFieldAssignValue(exprBody)) return true;
            return acc.Body is { Statements.Count: 1 } &&
                   acc.Body.Statements[0] is ExpressionStatementSyntax { Expression: var stmtExpr } &&
                   IsFieldAssignValue(stmtExpr);
        }
    }
}

internal sealed class PrimaryConstructorPass : ISyntaxLoweringPass
{
    public LanguageVersion IntroducedIn => LanguageVersion.CSharp12;

    public CompilationUnitSyntax Apply(CompilationUnitSyntax root, Dictionary<string, int> stats) =>
        (CompilationUnitSyntax)new Rewriter(stats).Visit(root);

    private sealed class Rewriter(Dictionary<string, int> stats) : CSharpSyntaxRewriter
    {
        private readonly Dictionary<string, int> _stats = stats;

        private void Bump(string key) => _stats[key] = _stats.TryGetValue(key, out var c) ? c + 1 : 1;

        public override SyntaxNode VisitClassDeclaration(ClassDeclarationSyntax node)
        {
            var visited = (ClassDeclarationSyntax)base.VisitClassDeclaration(node)!;
            return visited.ParameterList is null ? visited : LowerPrimaryConstructor(visited);
        }

        public override SyntaxNode VisitStructDeclaration(StructDeclarationSyntax node)
        {
            var visited = (StructDeclarationSyntax)base.VisitStructDeclaration(node)!;
            return visited.ParameterList is null ? visited : LowerPrimaryConstructor(visited);
        }

        private TypeDeclarationSyntax LowerPrimaryConstructor(TypeDeclarationSyntax typeDecl)
        {
            Bump("primary-constructor");
            var paramList = typeDecl.ParameterList!;
            var paramNames = paramList.Parameters.Select(p => p.Identifier.ValueText).ToHashSet(StringComparer.Ordinal);
            var eol = SyntaxTriviaHelpers.DetectEndOfLine(typeDecl);
            var memberIndent = SyntaxTriviaHelpers.GetIndent(typeDecl.OpenBraceToken) + "\t";

            var assignments = new List<StatementSyntax>();
            var newMembers = new List<MemberDeclarationSyntax>();

            foreach (var member in typeDecl.Members)
            {
                if (member is FieldDeclarationSyntax fieldDecl)
                {
                    var updatedVars = new List<VariableDeclaratorSyntax>();
                    var changed = false;
                    foreach (var variable in fieldDecl.Declaration.Variables)
                    {
                        if (variable.Initializer is { Value: IdentifierNameSyntax id } &&
                            paramNames.Contains(id.Identifier.ValueText))
                        {
                            var fieldName = variable.Identifier.ValueText;
                            var paramName = id.Identifier.ValueText;
                            var lhs = fieldName == paramName ? $"this.{fieldName}" : fieldName;
                            var stmt = SyntaxFactory.ParseStatement($"{memberIndent}\t{lhs} = {paramName};{eol}");
                            assignments.Add(stmt);
                            updatedVars.Add(variable.WithInitializer(null).WithTrailingTrivia(variable.Initializer.GetTrailingTrivia()));
                            changed = true;
                        }
                        else
                        {
                            updatedVars.Add(variable);
                        }
                    }

                    if (changed)
                    {
                        newMembers.Add(fieldDecl.WithDeclaration(
                            fieldDecl.Declaration.WithVariables(SyntaxFactory.SeparatedList(updatedVars))));
                        continue;
                    }
                }

                newMembers.Add(member);
            }

            string? baseCallSuffix = null;
            var updatedBaseList = typeDecl.BaseList;
            if (typeDecl.BaseList is not null)
            {
                var rewrittenBases = new List<BaseTypeSyntax>(typeDecl.BaseList.Types.Count);
                var baseListChanged = false;
                foreach (var baseType in typeDecl.BaseList.Types)
                {
                    if (baseType is PrimaryConstructorBaseTypeSyntax primaryBase)
                    {
                        baseCallSuffix = $" : base{primaryBase.ArgumentList.ToFullString().Trim()}";
                        rewrittenBases.Add(
                            SyntaxFactory.SimpleBaseType(primaryBase.Type.WithoutTrivia())
                                .WithLeadingTrivia(primaryBase.GetLeadingTrivia())
                                .WithTrailingTrivia(primaryBase.GetTrailingTrivia()));
                        baseListChanged = true;
                    }
                    else
                    {
                        rewrittenBases.Add(baseType);
                    }
                }

                if (baseListChanged)
                {
                    updatedBaseList = typeDecl.BaseList.WithTypes(
                        SyntaxFactory.SeparatedList(rewrittenBases, typeDecl.BaseList.Types.GetSeparators()));
                }
            }

            var ctorText = new StringBuilder();
            ctorText.Append(eol);
            ctorText.Append(memberIndent).Append("public ").Append(typeDecl.Identifier.ValueText)
                .Append(paramList.ToFullString().Trim());
            if (baseCallSuffix is not null)
                ctorText.Append(baseCallSuffix);
            ctorText.Append(eol);
            ctorText.Append(memberIndent).Append('{').Append(eol);
            foreach (var stmt in assignments)
                ctorText.Append(stmt.ToFullString());
            ctorText.Append(memberIndent).Append('}').Append(eol);

            var ctor = (ConstructorDeclarationSyntax)SyntaxFactory.ParseMemberDeclaration(ctorText.ToString())!;
            var insertIdx = newMembers.FindLastIndex(m => m is FieldDeclarationSyntax) + 1;
            newMembers.Insert(insertIdx, ctor);

            var trailingTrivia = paramList.GetTrailingTrivia();
            if (typeDecl.TypeParameterList is { } typeParams)
            {
                return typeDecl
                    .WithTypeParameterList(typeParams.WithTrailingTrivia(trailingTrivia))
                    .WithParameterList(null)
                    .WithBaseList(updatedBaseList)
                    .WithMembers(SyntaxFactory.List(newMembers));
            }

            var idWithTrivia = typeDecl.Identifier.WithTrailingTrivia(trailingTrivia);
            return typeDecl
                .WithIdentifier(idWithTrivia)
                .WithParameterList(null)
                .WithBaseList(updatedBaseList)
                .WithMembers(SyntaxFactory.List(newMembers));
        }
    }
}

internal sealed class FileScopedNamespacePass : ISyntaxLoweringPass
{
    public LanguageVersion IntroducedIn => LanguageVersion.CSharp10;

    public CompilationUnitSyntax Apply(CompilationUnitSyntax root, Dictionary<string, int> stats) =>
        (CompilationUnitSyntax)new Rewriter(stats).Visit(root);

    private sealed class Rewriter(Dictionary<string, int> stats) : CSharpSyntaxRewriter
    {
        private readonly Dictionary<string, int> _stats = stats;

        private void Bump(string key) => _stats[key] = _stats.TryGetValue(key, out var c) ? c + 1 : 1;

        public override SyntaxNode VisitFileScopedNamespaceDeclaration(FileScopedNamespaceDeclarationSyntax node)
        {
            Bump("file-scoped-namespace");
            var visited = (FileScopedNamespaceDeclarationSyntax)base.VisitFileScopedNamespaceDeclaration(node)!;

            var eol = SyntaxTriviaHelpers.DetectEndOfLine(visited);
            var indentedMembers = new SyntaxList<MemberDeclarationSyntax>(
                visited.Members.Select(m => SyntaxTriviaHelpers.IndentNode(m, "\t")));
            var indentedExterns = new SyntaxList<ExternAliasDirectiveSyntax>(
                visited.Externs.Select(e => SyntaxTriviaHelpers.IndentNode(e, "\t")));
            var indentedUsings = new SyntaxList<UsingDirectiveSyntax>(
                visited.Usings.Select(u => SyntaxTriviaHelpers.IndentNode(u, "\t")));

            var openBrace = SyntaxFactory.Token(
                SyntaxFactory.TriviaList(),
                SyntaxKind.OpenBraceToken,
                SyntaxFactory.TriviaList(SyntaxFactory.EndOfLine(eol)));

            var closeBrace = SyntaxFactory.Token(
                SyntaxFactory.TriviaList(SyntaxFactory.EndOfLine(eol)),
                SyntaxKind.CloseBraceToken,
                SyntaxFactory.TriviaList(visited.SemicolonToken.TrailingTrivia.Where(t => !t.IsKind(SyntaxKind.EndOfLineTrivia))));

            var nameWithEol = visited.Name.WithTrailingTrivia(SyntaxFactory.TriviaList(SyntaxFactory.EndOfLine(eol)));

            var semiComments = visited.SemicolonToken.TrailingTrivia
                .Where(t => t.IsKind(SyntaxKind.SingleLineCommentTrivia) || t.IsKind(SyntaxKind.MultiLineCommentTrivia))
                .ToArray();
            if (semiComments.Length > 0)
            {
                openBrace = openBrace.WithTrailingTrivia(
                    SyntaxFactory.TriviaList(semiComments).Add(SyntaxFactory.EndOfLine(eol)));
            }

            if (indentedUsings.Count > 0)
                indentedUsings = indentedUsings.Replace(indentedUsings[0], SyntaxTriviaHelpers.TrimLeadingBlankLines(indentedUsings[0]));
            else if (indentedMembers.Count > 0)
                indentedMembers = indentedMembers.Replace(indentedMembers[0], SyntaxTriviaHelpers.TrimLeadingBlankLines(indentedMembers[0]));

            return SyntaxFactory.NamespaceDeclaration(
                visited.AttributeLists,
                visited.Modifiers,
                visited.NamespaceKeyword,
                nameWithEol,
                openBrace,
                indentedExterns,
                indentedUsings,
                indentedMembers,
                closeBrace,
                SyntaxFactory.Token(SyntaxKind.None));
        }
    }
}

internal static class SyntaxTriviaHelpers
{
    public static string DetectEndOfLine(SyntaxNode node)
    {
        foreach (var trivia in node.DescendantTrivia())
        {
            if (trivia.IsKind(SyntaxKind.EndOfLineTrivia))
                return trivia.ToFullString();
        }

        return "\n";
    }

    public static string GetIndent(SyntaxToken token)
    {
        var last = token.LeadingTrivia.LastOrDefault(t => t.IsKind(SyntaxKind.WhitespaceTrivia));
        return last.ToFullString();
    }

    public static T TrimLeadingBlankLines<T>(T node) where T : SyntaxNode
    {
        var leading = node.GetLeadingTrivia();
        var idx = 0;
        while (idx < leading.Count)
        {
            if (leading[idx].IsKind(SyntaxKind.EndOfLineTrivia))
            {
                idx++;
                continue;
            }

            if (leading[idx].IsKind(SyntaxKind.WhitespaceTrivia) &&
                idx + 1 < leading.Count &&
                leading[idx + 1].IsKind(SyntaxKind.EndOfLineTrivia))
            {
                idx += 2;
                continue;
            }

            break;
        }

        return idx > 0 ? node.WithLeadingTrivia(leading.Skip(idx)) : node;
    }

    public static T IndentNode<T>(T node, string indent) where T : SyntaxNode
    {
        var tokens = node.DescendantTokens(descendIntoTrivia: false).ToArray();
        if (tokens.Length == 0) return node;

        var replacements = new Dictionary<SyntaxToken, SyntaxToken>();
        for (var i = 0; i < tokens.Length; i++)
        {
            var token = tokens[i];
            var newLeading = IndentTriviaList(token.LeadingTrivia, indent, atLineStart: i == 0);
            var newTrailing = IndentTriviaList(token.TrailingTrivia, indent, atLineStart: false);
            if (!newLeading.Equals(token.LeadingTrivia) || !newTrailing.Equals(token.TrailingTrivia))
                replacements[token] = token.WithLeadingTrivia(newLeading).WithTrailingTrivia(newTrailing);
        }

        return replacements.Count == 0
            ? node
            : node.ReplaceTokens(replacements.Keys, (orig, _) => replacements[orig]);
    }

    private static SyntaxTriviaList IndentTriviaList(SyntaxTriviaList list, string indent, bool atLineStart)
    {
        var result = new List<SyntaxTrivia>(list.Count + 4);
        var lineStart = atLineStart;

        for (var i = 0; i < list.Count; i++)
        {
            var t = list[i];
            if (t.IsKind(SyntaxKind.EndOfLineTrivia) ||
                t.IsKind(SyntaxKind.SingleLineDocumentationCommentTrivia))
            {
                if (t.IsKind(SyntaxKind.SingleLineDocumentationCommentTrivia))
                {
                    var docText = t.ToFullString();
                    var indentedDoc = ReindentDocComment(docText, indent, lineStart);
                    result.AddRange(SyntaxFactory.ParseLeadingTrivia(indentedDoc));
                    lineStart = indentedDoc.EndsWith('\n');
                }
                else
                {
                    result.Add(t);
                    lineStart = true;
                }

                continue;
            }

            if (lineStart)
            {
                if (t.IsKind(SyntaxKind.WhitespaceTrivia) &&
                    i + 1 < list.Count &&
                    list[i + 1].IsKind(SyntaxKind.EndOfLineTrivia))
                {
                    result.Add(t);
                    continue;
                }

                if (t.IsDirective)
                {
                    result.Add(t);
                    lineStart = true;
                    continue;
                }

                if (t.IsKind(SyntaxKind.WhitespaceTrivia))
                {
                    result.Add(SyntaxFactory.Whitespace(indent + t.ToFullString()));
                }
                else
                {
                    result.Add(SyntaxFactory.Whitespace(indent));
                    result.Add(t);
                }

                lineStart = false;
                continue;
            }

            result.Add(t);
        }

        if (lineStart)
            result.Add(SyntaxFactory.Whitespace(indent));

        return SyntaxFactory.TriviaList(result);
    }

    private static string ReindentDocComment(string text, string indent, bool prependFirstLine)
    {
        var sb = new StringBuilder(text.Length + indent.Length * 4);
        if (prependFirstLine && text.Length > 0 && text[0] is not ('\r' or '\n'))
            sb.Append(indent);

        for (var i = 0; i < text.Length; i++)
        {
            var ch = text[i];
            sb.Append(ch);
            if (ch == '\n' && i + 1 < text.Length && text[i + 1] is not ('\r' or '\n'))
                sb.Append(indent);
        }

        return sb.ToString();
    }
}
