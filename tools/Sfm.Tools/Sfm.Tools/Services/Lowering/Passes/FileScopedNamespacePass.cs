using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Sfm.Tools.Services.Roslyn;

namespace Sfm.Tools.Services.Lowering.Passes;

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

            var eol = SyntaxTriviaHelper.DetectEndOfLine(visited);
            var indentedMembers = new SyntaxList<MemberDeclarationSyntax>(
                visited.Members.Select(m => SyntaxTriviaHelper.IndentNode(m, "\t")));
            var indentedExterns = new SyntaxList<ExternAliasDirectiveSyntax>(
                visited.Externs.Select(e => SyntaxTriviaHelper.IndentNode(e, "\t")));
            var indentedUsings = new SyntaxList<UsingDirectiveSyntax>(
                visited.Usings.Select(u => SyntaxTriviaHelper.IndentNode(u, "\t")));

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
                indentedUsings = indentedUsings.Replace(indentedUsings[0], SyntaxTriviaHelper.TrimLeadingBlankLines(indentedUsings[0]));
            else if (indentedMembers.Count > 0)
                indentedMembers = indentedMembers.Replace(indentedMembers[0], SyntaxTriviaHelper.TrimLeadingBlankLines(indentedMembers[0]));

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
