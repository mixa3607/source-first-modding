using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Sfm.Tools.Services.Roslyn;

namespace Sfm.Tools.Services.Reconstruction;

public static class ReconstructionAttributeStamper
{
    public const string AttributeFileName = "SfmReconstructionAttribute.cs";

    public const string AttributeSource = """
        using System;

        namespace Sfm;

        [AttributeUsage(AttributeTargets.Class | AttributeTargets.Struct | AttributeTargets.Interface | AttributeTargets.Enum | AttributeTargets.Delegate, Inherited = false)]
        internal sealed class ReconstructionAttribute : Attribute
        {
            public string Model { get; set; } = string.Empty;
            public string Run { get; set; } = string.Empty;
            public int Notes { get; set; }
        }
        """;

    public static string StampAttribute(string source, string fullType, string model, string runId, int notesCount)
    {
        var parseOptions = new CSharpParseOptions(LanguageVersion.CSharp14);
        var tree = CSharpSyntaxTree.ParseText(source, parseOptions);
        var syntaxErrors = tree.GetDiagnostics().Where(d => d.Severity == DiagnosticSeverity.Error).ToList();
        if (syntaxErrors.Count > 0)
        {
            throw new InvalidDataException(
                $"Syntax error in reconstructed '{fullType}': {syntaxErrors[0].GetMessage()}");
        }

        var root = tree.GetRoot();
        var targetDecl = FindTargetTypeDeclaration(root, fullType)
                         ?? throw new InvalidDataException($"Target type declaration '{fullType}' not found in Candidate.cs.");

        var newline = source.Contains("\r\n", StringComparison.Ordinal) ? "\r\n" : "\n";
        var leadingTrivia = targetDecl.GetLeadingTrivia();
        var indent = ExtractIndent(leadingTrivia);

        var attrText =
            $"[Sfm.Reconstruction(Model = {SymbolDisplay.FormatLiteral(model, quote: true)}, Run = {SymbolDisplay.FormatLiteral(runId, quote: true)}, Notes = {notesCount})]";
        var parsedAttrList = SyntaxFactory.ParseCompilationUnit($"{attrText}\nclass _Dummy {{}}")
            .Members.OfType<ClassDeclarationSyntax>().Single().AttributeLists[0];

        // Remove any prior Sfm.Reconstruction attribute lists for idempotency.
        var cleanedLists = targetDecl.AttributeLists
            .Where(al => !al.Attributes.All(IsReconstructionAttribute))
            .ToList();

        var newAttrList = parsedAttrList
            .WithLeadingTrivia(leadingTrivia)
            .WithTrailingTrivia(SyntaxFactory.EndOfLine(newline));

        MemberDeclarationSyntax updatedDecl;
        if (cleanedLists.Count > 0)
        {
            cleanedLists[0] = cleanedLists[0].WithLeadingTrivia(SyntaxFactory.Whitespace(indent));
            cleanedLists.Insert(0, newAttrList);
            updatedDecl = targetDecl.WithAttributeLists(SyntaxFactory.List(cleanedLists));
        }
        else
        {
            var strippedTarget = targetDecl.WithLeadingTrivia(SyntaxFactory.Whitespace(indent));
            updatedDecl = strippedTarget.WithAttributeLists(SyntaxFactory.SingletonList(newAttrList));
        }

        var updatedSource = root.ReplaceNode(targetDecl, updatedDecl).ToFullString();
        var verifyTree = CSharpSyntaxTree.ParseText(updatedSource, parseOptions);
        var postErrors = verifyTree.GetDiagnostics().Where(d => d.Severity == DiagnosticSeverity.Error).ToList();
        if (postErrors.Count > 0)
        {
            throw new InvalidDataException(
                $"Stamped '{fullType}' failed syntax verification: {postErrors[0].GetMessage()}");
        }

        return updatedSource;
    }

    private static bool IsReconstructionAttribute(AttributeSyntax attr)
    {
        var text = attr.Name.ToString();
        return text is "Sfm.Reconstruction" or "Sfm.ReconstructionAttribute"
            or "global::Sfm.Reconstruction" or "global::Sfm.ReconstructionAttribute";
    }

    private static MemberDeclarationSyntax? FindTargetTypeDeclaration(SyntaxNode root, string fullType)
    {
        var (expectedNs, expectedName, expectedArity) = TypeNameHelper.SplitGenericArity(fullType);

        foreach (var decl in root.DescendantNodes().OfType<MemberDeclarationSyntax>())
        {
            if (decl is not (BaseTypeDeclarationSyntax or DelegateDeclarationSyntax))
                continue;
            if (decl.Parent is BaseTypeDeclarationSyntax)
                continue;
            var identifier = decl switch
            {
                BaseTypeDeclarationSyntax baseType => baseType.Identifier.ValueText,
                DelegateDeclarationSyntax delegateDecl => delegateDecl.Identifier.ValueText,
                _ => string.Empty,
            };
            if (!string.Equals(identifier, expectedName, StringComparison.Ordinal))
                continue;
            var actualArity = decl switch
            {
                TypeDeclarationSyntax typeDecl => typeDecl.TypeParameterList?.Parameters.Count ?? 0,
                DelegateDeclarationSyntax delegateDecl => delegateDecl.TypeParameterList?.Parameters.Count ?? 0,
                _ => 0,
            };
            if (actualArity != expectedArity)
                continue;

            var nsParts = new Stack<string>();
            for (var parent = decl.Parent; parent is not null; parent = parent.Parent)
            {
                if (parent is BaseNamespaceDeclarationSyntax nsDecl)
                    nsParts.Push(nsDecl.Name.ToString());
            }

            var actualNs = string.Join('.', nsParts);
            if (string.Equals(actualNs, expectedNs, StringComparison.Ordinal))
                return decl;
        }

        return null;
    }

    private static string ExtractIndent(SyntaxTriviaList trivia)
    {
        for (var i = trivia.Count - 1; i >= 0; i--)
        {
            if (trivia[i].IsKind(SyntaxKind.WhitespaceTrivia))
                return trivia[i].ToFullString();
            if (trivia[i].IsKind(SyntaxKind.EndOfLineTrivia))
                return string.Empty;
        }

        return string.Empty;
    }
}
