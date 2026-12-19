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
}
