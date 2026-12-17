using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Sfm.Tools.Services.Lowering.Passes;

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
            if (visited.AccessorList is null)
                return visited;

            var usesFieldKeyword = visited.AccessorList.DescendantNodes()
                .OfType<FieldExpressionSyntax>()
                .Any();
            if (!usesFieldKeyword)
                return visited;

            var accessors = visited.AccessorList.Accessors;
            var allTrivial = true;
            foreach (var acc in accessors)
            {
                if (acc.Body is null && acc.ExpressionBody is null)
                    continue;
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
            if (acc.ExpressionBody is { Expression: FieldExpressionSyntax })
                return true;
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

            if (acc.ExpressionBody is { Expression: var exprBody } && IsFieldAssignValue(exprBody))
                return true;
            return acc.Body is { Statements.Count: 1 } &&
                   acc.Body.Statements[0] is ExpressionStatementSyntax { Expression: var stmtExpr } &&
                   IsFieldAssignValue(stmtExpr);
        }
    }
}
