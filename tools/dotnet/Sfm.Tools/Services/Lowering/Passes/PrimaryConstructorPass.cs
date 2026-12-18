using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Sfm.Tools.Services.Roslyn;

namespace Sfm.Tools.Services.Lowering.Passes;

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
            var eol = SyntaxTriviaHelper.DetectEndOfLine(typeDecl);
            var memberIndent = SyntaxTriviaHelper.GetLineIndent(typeDecl.OpenBraceToken) + "\t";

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
