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

        namespace Sfm
        {
            [AttributeUsage(AttributeTargets.Class | AttributeTargets.Struct | AttributeTargets.Interface | AttributeTargets.Enum | AttributeTargets.Delegate, Inherited = false)]
            internal sealed class ReconstructionAttribute : Attribute
            {
                public string Model { get; set; } = string.Empty;
                public string Run { get; set; } = string.Empty;
                public int Notes { get; set; }
            }
        }
        """;

    public static string StampAttribute(
        string source,
        string fullType,
        string model,
        string runId,
        int notesCount,
        LanguageVersion languageVersion = LanguageVersion.CSharp9)
    {
        var parseOptions = new CSharpParseOptions(languageVersion);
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

        var newline = SyntaxTriviaHelper.DetectEndOfLine(root);
        var leadingTrivia = targetDecl.GetLeadingTrivia();
        var indent = SyntaxTriviaHelper.GetLineIndent(leadingTrivia);

        var attrText =
            $"[Sfm.Reconstruction(Model = {SymbolDisplay.FormatLiteral(model, quote: true)}, Run = {SymbolDisplay.FormatLiteral(runId, quote: true)}, Notes = {notesCount})]";
        var parsedAttrList = SyntaxFactory.ParseCompilationUnit($"{attrText}\nclass _Dummy {{}}")
            .Members.OfType<ClassDeclarationSyntax>().Single().AttributeLists[0];

        // Remove any prior Sfm.Reconstruction attributes (including unqualified [Reconstruction] when `using Sfm;` is in scope).
        var hasSfmUsing = HasSfmUsing(root, targetDecl);
        var cleanedLists = new List<AttributeListSyntax>();
        foreach (var al in targetDecl.AttributeLists)
        {
            var remaining = al.Attributes.Where(a => !IsReconstructionAttribute(a, hasSfmUsing)).ToList();
            if (remaining.Count == 0)
                continue;
            cleanedLists.Add(remaining.Count == al.Attributes.Count
                ? al
                : al.WithAttributes(SyntaxFactory.SeparatedList(remaining)));
        }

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

        return root.ReplaceNode(targetDecl, updatedDecl).ToFullString();
    }

    public static bool HasStampedAttribute(SyntaxNode root)
    {
        foreach (var (decl, _, _, _) in RoslynSymbolHelper.EnumerateTopLevelTypeDeclarations(root))
        {
            foreach (var al in decl.AttributeLists)
            {
                if (al.Attributes.Any(IsQualifiedReconstructionAttribute))
                    return true;
            }
        }

        return false;
    }

    private static bool IsQualifiedReconstructionAttribute(AttributeSyntax attr)
    {
        var text = attr.Name.ToString();
        return text is "Sfm.Reconstruction" or "Sfm.ReconstructionAttribute"
            or "global::Sfm.Reconstruction" or "global::Sfm.ReconstructionAttribute";
    }

    private static bool IsReconstructionAttribute(AttributeSyntax attr, bool hasSfmUsing)
    {
        if (IsQualifiedReconstructionAttribute(attr))
            return true;
        if (!hasSfmUsing)
            return false;
        var text = attr.Name.ToString();
        return text is "Reconstruction" or "ReconstructionAttribute";
    }

    private static bool HasSfmUsing(SyntaxNode root, SyntaxNode targetDecl)
    {
        if (root is CompilationUnitSyntax cu && cu.Usings.Any(IsSfmUsingDirective))
            return true;
        foreach (var ns in targetDecl.Ancestors().OfType<BaseNamespaceDeclarationSyntax>())
        {
            if (ns.Usings.Any(IsSfmUsingDirective))
                return true;
        }

        return false;
    }

    private static bool IsSfmUsingDirective(UsingDirectiveSyntax u) =>
        u.Alias is null && u.StaticKeyword.IsKind(SyntaxKind.None) &&
        u.Name?.ToString() is "Sfm" or "global::Sfm";

    private static MemberDeclarationSyntax? FindTargetTypeDeclaration(SyntaxNode root, string fullType)
    {
        var (expectedNs, expectedName, expectedArity) = TypeNameHelper.SplitGenericArity(fullType);

        foreach (var (decl, actualNs, name, typeParams) in RoslynSymbolHelper.EnumerateTopLevelTypeDeclarations(root))
        {
            if (string.Equals(name, expectedName, StringComparison.Ordinal) &&
                (typeParams?.Parameters.Count ?? 0) == expectedArity &&
                string.Equals(actualNs, expectedNs, StringComparison.Ordinal))
            {
                return decl;
            }
        }

        return null;
    }
}
