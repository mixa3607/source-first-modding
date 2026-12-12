using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

namespace Sfm.Tools.Commands.Polish;

internal static class PolishSyntaxRewriter
{
    private const string CommentAnnotationKind = "Sfm.Polish.Comment";

    public static (string ModifiedSource, int AppliedComments) Rewrite(
        SyntaxNode root,
        Dictionary<SyntaxToken, string> tokenReplacements,
        List<(SyntaxNode TargetNode, string Summary)> resolvedComments)
    {
        var commentMap = new Dictionary<SyntaxAnnotation, string>();
        var nodeToAnnotation = new Dictionary<SyntaxNode, SyntaxAnnotation>();
        foreach (var (node, summary) in resolvedComments)
        {
            var ann = new SyntaxAnnotation(CommentAnnotationKind);
            nodeToAnnotation[node] = ann;
            commentMap[ann] = summary;
        }

        var workingRoot = root;
        if (nodeToAnnotation.Count > 0 || tokenReplacements.Count > 0)
        {
            workingRoot = workingRoot.ReplaceSyntax(
                nodes: nodeToAnnotation.Count > 0 ? nodeToAnnotation.Keys : null,
                computeReplacementNode: nodeToAnnotation.Count > 0
                    ? (orig, rewritten) => rewritten.WithAdditionalAnnotations(nodeToAnnotation[orig])
                    : null,
                tokens: tokenReplacements.Count > 0 ? tokenReplacements.Keys : null,
                computeReplacementToken: tokenReplacements.Count > 0
                    ? (orig, rewritten) => SyntaxFactory.Identifier(
                        rewritten.LeadingTrivia,
                        tokenReplacements[orig],
                        rewritten.TrailingTrivia)
                    : null,
                trivia: null,
                computeReplacementTrivia: null);
        }

        var appliedComments = 0;
        if (commentMap.Count > 0)
        {
            var newline = DetectNewLine(root.ToFullString());
            var annotatedNodes = workingRoot.GetAnnotatedNodes(CommentAnnotationKind).ToList();
            workingRoot = workingRoot.ReplaceNodes(
                annotatedNodes,
                (_, rewritten) =>
                {
                    var ann = rewritten.GetAnnotations(CommentAnnotationKind).First();
                    var summary = commentMap[ann];
                    return ApplyXmlDocComment(rewritten, summary, newline).WithoutAnnotations(CommentAnnotationKind);
                });
            appliedComments = annotatedNodes.Count;
        }

        return (workingRoot.ToFullString(), appliedComments);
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
}
