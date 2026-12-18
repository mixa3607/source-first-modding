using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

namespace Sfm.Tools.Services.Roslyn;

public static class SyntaxTriviaHelper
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

    public static string GetLineIndent(SyntaxToken token) => GetLineIndent(token.LeadingTrivia);

    public static string GetLineIndent(SyntaxTriviaList leading)
    {
        var lineStart = 0;
        for (var i = leading.Count - 1; i >= 0; i--)
        {
            if (leading[i].IsKind(SyntaxKind.EndOfLineTrivia))
            {
                lineStart = i + 1;
                break;
            }
        }

        return lineStart < leading.Count && leading[lineStart].IsKind(SyntaxKind.WhitespaceTrivia)
            ? leading[lineStart].ToFullString()
            : string.Empty;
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
        if (tokens.Length == 0)
            return node;

        var replacements = new Dictionary<SyntaxToken, SyntaxToken>();
        for (var i = 0; i < tokens.Length; i++)
        {
            var token = tokens[i];
            var newLeading = IndentTriviaList(token.LeadingTrivia, indent, atLineStart: i == 0 || EndsWithNewLine(tokens[i - 1].TrailingTrivia), indentBeforeToken: true);
            var newTrailing = IndentTriviaList(token.TrailingTrivia, indent, atLineStart: false, indentBeforeToken: false);
            if (!newLeading.Equals(token.LeadingTrivia) || !newTrailing.Equals(token.TrailingTrivia))
                replacements[token] = token.WithLeadingTrivia(newLeading).WithTrailingTrivia(newTrailing);
        }

        return replacements.Count == 0
            ? node
            : node.ReplaceTokens(replacements.Keys, (orig, _) => replacements[orig]);
    }

    private static bool EndsWithNewLine(SyntaxTriviaList list) =>
        list.Count > 0 && list[^1].IsKind(SyntaxKind.EndOfLineTrivia);

    private static SyntaxTriviaList IndentTriviaList(
        SyntaxTriviaList list,
        string indent,
        bool atLineStart,
        bool indentBeforeToken)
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

        if (lineStart && indentBeforeToken)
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
