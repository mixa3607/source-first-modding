using System.Text;
using AsmResolver.DotNet;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.Extensions.Logging;
using Sfm.Tools.Commands.Reconstruction.Verification;

namespace Sfm.Tools.Commands.Lower;

internal sealed record LowerResult(
    bool Passed,
    int FilesProcessed,
    int FilesModified,
    int SyntaxErrors,
    int? SemanticErrors,
    Dictionary<string, int> Rewrites,
    List<string> SampleErrors);

internal sealed class CSharp9LowerService(ILogger<CSharp9LowerService> logger)
{
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);
    private readonly ILogger<CSharp9LowerService> _logger = logger;

    public LowerResult Lower(
        string inputDir,
        string outputDir,
        string? dummyDllDir,
        string? assemblyName = null)
    {
        var fullInput = Path.GetFullPath(inputDir);
        var fullOutput = Path.GetFullPath(outputDir);
        if (!Directory.Exists(fullInput))
            throw new DirectoryNotFoundException($"Input directory not found: '{fullInput}'.");

        var resolvedAssemblyName = string.IsNullOrWhiteSpace(assemblyName)
            ? "Assembly-CSharp"
            : assemblyName.Trim();

        var csFiles = EnumerateSourceFiles(fullInput);
        var parse14 = CSharpParseOptions.Default.WithLanguageVersion(LanguageVersion.CSharp14);
        var parse9 = CSharpParseOptions.Default.WithLanguageVersion(LanguageVersion.CSharp9);

        var rewrittenCount = 0;
        var stats = new Dictionary<string, int>(StringComparer.Ordinal);
        var loweredTrees = new List<SyntaxTree>(csFiles.Count);

        Directory.CreateDirectory(fullOutput);
        var fullOutputWithSep = fullOutput.EndsWith(Path.DirectorySeparatorChar)
            ? fullOutput
            : fullOutput + Path.DirectorySeparatorChar;

        foreach (var file in csFiles)
        {
            var rel = Path.GetRelativePath(fullInput, file);
            var text = File.ReadAllText(file, Encoding.UTF8);
            var tree = CSharpSyntaxTree.ParseText(text, parse14, path: rel);
            var root = (CompilationUnitSyntax)tree.GetRoot();

            var rewriter = new CSharp9Rewriter(stats);
            var nextRoot = (CompilationUnitSyntax)rewriter.Visit(root);
            var nextText = nextRoot.ToFullString();

            if (!string.Equals(text, nextText, StringComparison.Ordinal))
                rewrittenCount++;

            var destPath = Path.GetFullPath(Path.Combine(fullOutput, rel));
            if (!destPath.StartsWith(fullOutputWithSep, StringComparison.Ordinal))
                throw new InvalidDataException($"Destination path escapes output directory: '{destPath}'.");

            Directory.CreateDirectory(Path.GetDirectoryName(destPath)!);
            if (!File.Exists(destPath) || !string.Equals(File.ReadAllText(destPath, Encoding.UTF8), nextText, StringComparison.Ordinal))
                File.WriteAllText(destPath, nextText, Utf8NoBom);

            loweredTrees.Add(CSharpSyntaxTree.ParseText(nextText, parse9, path: rel));
        }

        var syntaxErrors = loweredTrees
            .SelectMany(t => t.GetDiagnostics())
            .Where(d => d.Severity == DiagnosticSeverity.Error)
            .ToArray();

        int? semanticErrorCount = null;
        var sampleErrors = syntaxErrors.Take(30).Select(d => d.ToString()).ToList();

        if (!string.IsNullOrWhiteSpace(dummyDllDir))
        {
            var fullDummyDir = Path.GetFullPath(dummyDllDir);
            if (!Directory.Exists(fullDummyDir))
                throw new DirectoryNotFoundException($"DummyDll directory not found: '{fullDummyDir}'.");

            var refs = new List<MetadataReference>();
            foreach (var bclPath in ResolveBclReferenceAssemblies())
            {
                refs.Add(MetadataReference.CreateFromFile(bclPath));
            }

            var dummySkip = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            {
                resolvedAssemblyName + ".dll",
                "mscorlib.dll",
                "netstandard.dll",
            };
            foreach (var dll in Directory.EnumerateFiles(fullDummyDir, "*.dll").OrderBy(p => p, StringComparer.Ordinal))
            {
                var name = Path.GetFileName(dll);
                if (dummySkip.Contains(name) || name.StartsWith("System.", StringComparison.OrdinalIgnoreCase))
                    continue;
                if (string.Equals(name, "UnityEngine.CoreModule.dll", StringComparison.OrdinalIgnoreCase))
                {
                    var module = ModuleDefinition.FromFile(dll);
                    if (CandidateCompiler.RestoreStrippedAttributePropertyGetters(module))
                    {
                        using var ms = new MemoryStream();
                        module.Write(ms);
                        refs.Add(MetadataReference.CreateFromImage(ms.ToArray()));
                        continue;
                    }
                }

                refs.Add(MetadataReference.CreateFromFile(dll));
            }

            var compilation = CSharpCompilation.Create(
                resolvedAssemblyName,
                loweredTrees,
                refs,
                new CSharpCompilationOptions(
                    OutputKind.DynamicallyLinkedLibrary,
                    allowUnsafe: true,
                    concurrentBuild: true,
                    assemblyIdentityComparer: DesktopAssemblyIdentityComparer.Default));

            var semErrors = compilation.GetDiagnostics()
                .Where(d => d.Severity == DiagnosticSeverity.Error)
                .ToArray();
            semanticErrorCount = semErrors.Length;
            foreach (var diag in semErrors.Take(Math.Max(0, 30 - sampleErrors.Count)))
                sampleErrors.Add(diag.ToString());
        }

        var passed = syntaxErrors.Length == 0 && (semanticErrorCount is null or 0);
        _logger.LogInformation(
            "Lowered {Files} C# files ({Modified} modified, {SyntaxErrors} C# 9.0 syntax errors) to {OutputDir}",
            csFiles.Count, rewrittenCount, syntaxErrors.Length, fullOutput);

        return new LowerResult(
            passed,
            csFiles.Count,
            rewrittenCount,
            syntaxErrors.Length,
            semanticErrorCount,
            stats,
            sampleErrors);
    }

    private static List<string> EnumerateSourceFiles(string rootDir)
    {
        var files = new List<string>();
        var stack = new Stack<string>();
        stack.Push(rootDir);

        while (stack.Count > 0)
        {
            var current = stack.Pop();
            foreach (var subDir in Directory.EnumerateDirectories(current))
            {
                var name = Path.GetFileName(subDir);
                if (string.Equals(name, "bin", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(name, "obj", StringComparison.OrdinalIgnoreCase) ||
                    name.StartsWith('.'))
                {
                    continue;
                }

                stack.Push(subDir);
            }

            foreach (var file in Directory.EnumerateFiles(current, "*.cs"))
                files.Add(Path.GetFullPath(file));
        }

        files.Sort(StringComparer.Ordinal);
        return files;
    }

    private static IEnumerable<string> ResolveBclReferenceAssemblies()
    {
        var runtimeAssemblyDir = Path.GetDirectoryName(typeof(object).Assembly.Location);
        if (!string.IsNullOrEmpty(runtimeAssemblyDir))
        {
            var dir = new DirectoryInfo(runtimeAssemblyDir);
            while (dir is not null)
            {
                var refPackParent = Path.Combine(dir.FullName, "packs", "Microsoft.NETCore.App.Ref");
                if (Directory.Exists(refPackParent))
                {
                    var net10Dir = Directory.EnumerateDirectories(refPackParent)
                        .OrderByDescending(d => Path.GetFileName(d), StringComparer.Ordinal)
                        .Select(d => Path.Combine(d, "ref", "net10.0"))
                        .FirstOrDefault(Directory.Exists);
                    if (net10Dir is not null)
                        return Directory.EnumerateFiles(net10Dir, "*.dll").OrderBy(p => p, StringComparer.Ordinal).ToList();
                }

                dir = dir.Parent;
            }
        }

        var tpa = AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES") as string;
        if (!string.IsNullOrEmpty(tpa))
        {
            return tpa.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries)
                .Where(File.Exists)
                .Where(p =>
                {
                    var name = Path.GetFileName(p);
                    return name.StartsWith("System.", StringComparison.OrdinalIgnoreCase) ||
                           name.Equals("mscorlib.dll", StringComparison.OrdinalIgnoreCase) ||
                           name.Equals("netstandard.dll", StringComparison.OrdinalIgnoreCase);
                });
        }

        return [];
    }

    private sealed class CSharp9Rewriter(Dictionary<string, int> stats) : CSharpSyntaxRewriter
    {
        private readonly Dictionary<string, int> _stats = stats;

        private void Bump(string key) => _stats[key] = _stats.TryGetValue(key, out var c) ? c + 1 : 1;

        public override SyntaxNode VisitFileScopedNamespaceDeclaration(FileScopedNamespaceDeclarationSyntax node)
        {
            Bump("file-scoped-namespace");
            var visited = (FileScopedNamespaceDeclarationSyntax)base.VisitFileScopedNamespaceDeclaration(node)!;

            var eol = DetectEndOfLine(visited);
            var indentedMembers = new SyntaxList<MemberDeclarationSyntax>(
                visited.Members.Select(m => IndentNode(m, "\t")));
            var indentedExterns = new SyntaxList<ExternAliasDirectiveSyntax>(
                visited.Externs.Select(e => IndentNode(e, "\t")));
            var indentedUsings = new SyntaxList<UsingDirectiveSyntax>(
                visited.Usings.Select(u => IndentNode(u, "\t")));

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
                indentedUsings = indentedUsings.Replace(indentedUsings[0], TrimLeadingBlankLines(indentedUsings[0]));
            else if (indentedMembers.Count > 0)
                indentedMembers = indentedMembers.Replace(indentedMembers[0], TrimLeadingBlankLines(indentedMembers[0]));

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
            var eol = DetectEndOfLine(typeDecl);
            var memberIndent = GetIndent(typeDecl.OpenBraceToken) + "\t";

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

            var ctorText = new StringBuilder();
            ctorText.Append(eol);
            ctorText.Append(memberIndent).Append("public ").Append(typeDecl.Identifier.ValueText)
                .Append(paramList.ToFullString().Trim()).Append(eol);
            ctorText.Append(memberIndent).Append('{').Append(eol);
            foreach (var stmt in assignments)
                ctorText.Append(stmt.ToFullString());
            ctorText.Append(memberIndent).Append('}').Append(eol);

            var ctor = (ConstructorDeclarationSyntax)SyntaxFactory.ParseMemberDeclaration(ctorText.ToString())!;
            var insertIdx = newMembers.FindLastIndex(m => m is FieldDeclarationSyntax) + 1;
            newMembers.Insert(insertIdx, ctor);

            var idWithTrivia = typeDecl.Identifier.WithTrailingTrivia(paramList.GetTrailingTrivia());
            return typeDecl
                .WithIdentifier(idWithTrivia)
                .WithParameterList(null)
                .WithMembers(SyntaxFactory.List(newMembers));
        }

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

        private static string DetectEndOfLine(SyntaxNode node)
        {
            foreach (var trivia in node.DescendantTrivia())
            {
                if (trivia.IsKind(SyntaxKind.EndOfLineTrivia))
                    return trivia.ToFullString();
            }

            return "\n";
        }

        private static string GetIndent(SyntaxToken token)
        {
            var last = token.LeadingTrivia.LastOrDefault(t => t.IsKind(SyntaxKind.WhitespaceTrivia));
            return last.ToFullString();
        }

        private static T TrimLeadingBlankLines<T>(T node) where T : SyntaxNode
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

        private static T IndentNode<T>(T node, string indent) where T : SyntaxNode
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
                        if (lineStart)
                            result.Add(SyntaxFactory.Whitespace(indent));
                        result.Add(t);
                        lineStart = t.ToFullString().EndsWith('\n');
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
    }
}
