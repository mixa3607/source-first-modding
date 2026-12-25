using System.Text;
using System.Text.RegularExpressions;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Sfm.Common.Services;
using Sfm.Tools.Services.Roslyn;
using Sfm.Tools.Services.Unity.Yaml;

namespace Sfm.Tools.Services.Unity.Bootstrap;

/// <summary>
/// Overlays reconstructed/polished C# scripts onto an AssetRipper-exported Unity scripts tree,
/// preserving <c>&lt;guidPrefix&gt;/</c> case-collision subdirectories and splitting ILSpy-merged
/// case-colliding type files back into their per-MonoScript destination files without breaking GUIDs.
/// </summary>
internal static class UnityScriptOverlayHelper
{
    private static readonly CSharpParseOptions ParseOptions =
        CSharpParseOptions.Default.WithLanguageVersion(LanguageVersion.Preview);

    private sealed record DisambiguatedScriptTarget(string ExactStem, string DestPath);

    public static (int Copied, int Skipped) OverlayScripts(
        string srcDir,
        string destRoot,
        string projectRoot,
        IReadOnlyList<Regex> excludeMatchers,
        Action<string, string> ensureCsMeta,
        bool dryRun)
    {
        var disambiguatedByLogicalRel = IndexDisambiguatedScripts(destRoot, projectRoot);
        var copied = 0;
        var skipped = 0;

        foreach (var srcFile in Directory.EnumerateFiles(srcDir, "*", SearchOption.AllDirectories)
                     .OrderBy(static p => p, StringComparer.Ordinal))
        {
            var rel = PathSafety.GetRelativeUnixPath(srcDir, srcFile);
            if (UnityBootstrapGlob.IsExcluded(rel, excludeMatchers))
            {
                skipped++;
                continue;
            }

            var defaultDestFile = Path.Combine(destRoot, rel.Replace('/', Path.DirectorySeparatorChar));
            if (rel.EndsWith(".cs", StringComparison.OrdinalIgnoreCase) &&
                disambiguatedByLogicalRel.TryGetValue(rel, out var targets) &&
                TryOverlayDisambiguatedScript(srcFile, rel, defaultDestFile, targets, dryRun, out var writtenCount))
            {
                copied += writtenCount;
                continue;
            }

            if (!dryRun)
            {
                FileOps.CopyFileIfChanged(srcFile, defaultDestFile);
                if (rel.EndsWith(".cs", StringComparison.OrdinalIgnoreCase))
                    ensureCsMeta(projectRoot, defaultDestFile);
            }

            copied++;
        }

        return (copied, skipped);
    }

    private static Dictionary<string, List<DisambiguatedScriptTarget>> IndexDisambiguatedScripts(
        string destRoot,
        string projectRoot)
    {
        var map = new Dictionary<string, List<DisambiguatedScriptTarget>>(StringComparer.OrdinalIgnoreCase);
        if (!Directory.Exists(destRoot))
            return map;

        foreach (var file in Directory.EnumerateFiles(destRoot, "*", SearchOption.AllDirectories)
                     .Where(static p => p.EndsWith(".cs", StringComparison.OrdinalIgnoreCase))
                     .OrderBy(static p => p, StringComparer.Ordinal))
        {
            var rel = PathSafety.GetRelativeUnixPath(destRoot, file);
            var lastSlash = rel.LastIndexOf('/');
            if (lastSlash < 0)
                continue;

            var guid = UnityMetaFileHelper.TryReadGuid($"{file}.meta");
            if (guid is null)
                continue;

            if (!PathSafety.TryGetRelativeUnixPath(projectRoot, file, out var projectRel))
                continue;

            var projSlash = projectRel.LastIndexOf('/');
            if (projSlash < 0 ||
                !UnityCollisionPathRules.TryStripCollisionSubdirectory(projectRel[..projSlash], guid, out _))
            {
                continue;
            }

            var dir = rel[..lastSlash];
            var fileName = rel[(lastSlash + 1)..];
            var dirSlash = dir.LastIndexOf('/');
            var parentDir = dirSlash < 0 ? string.Empty : dir[..dirSlash];
            var logicalRel = string.IsNullOrEmpty(parentDir) ? fileName : $"{parentDir}/{fileName}";
            var exactStem = Path.GetFileNameWithoutExtension(fileName);

            if (!map.TryGetValue(logicalRel, out var list))
            {
                list = [];
                map[logicalRel] = list;
            }

            list.Add(new DisambiguatedScriptTarget(exactStem, Path.GetFullPath(file)));
        }

        return map;
    }

    private static bool TryOverlayDisambiguatedScript(
        string srcFile,
        string rel,
        string defaultDestFile,
        IReadOnlyList<DisambiguatedScriptTarget> targets,
        bool dryRun,
        out int writtenCount)
    {
        writtenCount = 0;

        var targetsByStem = new Dictionary<string, DisambiguatedScriptTarget>(StringComparer.Ordinal);
        foreach (var target in targets)
        {
            if (!targetsByStem.TryAdd(target.ExactStem, target))
            {
                throw new InvalidDataException(
                    $"Ambiguous disambiguated script targets sharing stem '{target.ExactStem}' for '{rel}': " +
                    $"'{targetsByStem[target.ExactStem].DestPath}' and '{target.DestPath}'.");
            }
        }

        var srcText = File.ReadAllText(srcFile, Encoding.UTF8);
        var tree = CSharpSyntaxTree.ParseText(srcText, ParseOptions);
        var root = tree.GetCompilationUnitRoot();

        var topLevelDecls = RoslynSymbolHelper.EnumerateTopLevelTypeDeclarations(root).ToList();
        var declarationsByTarget = new Dictionary<DisambiguatedScriptTarget, HashSet<MemberDeclarationSyntax>>();
        var unmatchedDeclarations = new List<MemberDeclarationSyntax>();
        foreach (var (decl, _, name, _) in topLevelDecls)
        {
            if (targetsByStem.TryGetValue(name, out var matchedTarget))
            {
                if (!declarationsByTarget.TryGetValue(matchedTarget, out var set))
                {
                    set = new HashSet<MemberDeclarationSyntax>();
                    declarationsByTarget[matchedTarget] = set;
                }

                set.Add(decl);
            }
            else
            {
                unmatchedDeclarations.Add(decl);
            }
        }

        var srcStem = Path.GetFileNameWithoutExtension(rel);

        if (declarationsByTarget.Count <= 1)
        {
            if (targets.Count > 1 && HasTopLevelDisabledConditionalCode(root, topLevelDecls.Select(static d => d.Declaration)))
            {
                throw new InvalidDataException(
                    $"Cannot safely overlay script '{srcFile}' across {targets.Count} disambiguated targets: " +
                    "inactive #if branch may hide colliding top-level type declarations.");
            }

            DisambiguatedScriptTarget? singleTarget;
            if (declarationsByTarget.Count == 1)
                singleTarget = declarationsByTarget.Keys.First();
            else
                targetsByStem.TryGetValue(srcStem, out singleTarget);

            if (singleTarget is null)
                return false;

            if (!dryRun)
            {
                FileOps.CopyFileIfChanged(srcFile, singleTarget.DestPath);
                DeleteStaleDefaultScripts(defaultDestFile, [singleTarget]);
            }

            writtenCount = 1;
            return true;
        }

        // Multiple disambiguated MonoScript targets were merged into one source file (e.g. ILSpy merging
        // case-colliding classes like 'rig' and 'Rig' into 'rig.cs'): split by exact top-level type name.
        if (HasTopLevelDisabledConditionalCode(root, topLevelDecls.Select(static d => d.Declaration)))
        {
            throw new InvalidDataException(
                $"Cannot safely split merged case-colliding script '{srcFile}' across {declarationsByTarget.Count} disambiguated targets: " +
                "top-level inactive #if branch would be duplicated across split files or hide colliding declarations.");
        }

        if (root.Members.OfType<GlobalStatementSyntax>().Any() ||
            root.GetDiagnostics().Any(static d => d.Severity == DiagnosticSeverity.Error))
        {
            throw new InvalidDataException(
                $"Cannot safely split merged case-colliding script '{srcFile}' across {declarationsByTarget.Count} disambiguated targets due to syntax errors or top-level statements.");
        }

        var orderedTargets = declarationsByTarget.Keys
            .OrderBy(static t => t.DestPath, StringComparer.Ordinal)
            .ToList();

        if (unmatchedDeclarations.Count > 0)
        {
            var owner = orderedTargets.FirstOrDefault(t => string.Equals(t.ExactStem, srcStem, StringComparison.Ordinal))
                        ?? orderedTargets[0];
            foreach (var extra in unmatchedDeclarations)
                declarationsByTarget[owner].Add(extra);
        }

        var renderedOutputs = new List<(DisambiguatedScriptTarget Target, string Content)>(orderedTargets.Count);
        for (var i = 0; i < orderedTargets.Count; i++)
        {
            var target = orderedTargets[i];
            var keep = declarationsByTarget[target];
            var filteredRoot = FilterCompilationUnit(root, keep, keepFileSingletons: i == 0);
            var rendered = filteredRoot.ToFullString();
            if (!rendered.EndsWith('\n'))
                rendered += "\n";

            var checkTree = CSharpSyntaxTree.ParseText(rendered, ParseOptions);
            if (checkTree.GetDiagnostics().Any(static d => d.Severity == DiagnosticSeverity.Error))
            {
                throw new InvalidDataException(
                    $"Splitting merged case-colliding script '{srcFile}' for target '{target.ExactStem}' produced invalid C# (e.g. unmatched preprocessor directives).");
            }

            renderedOutputs.Add((target, rendered));
        }

        if (!dryRun)
        {
            foreach (var (target, content) in renderedOutputs)
                FileOps.WriteAllTextUtf8IfChanged(target.DestPath, content);

            DeleteStaleDefaultScripts(defaultDestFile, orderedTargets);
        }

        writtenCount = renderedOutputs.Count;
        return true;
    }

    private static bool HasTopLevelDisabledConditionalCode(
        CompilationUnitSyntax root,
        IEnumerable<MemberDeclarationSyntax> topLevelDecls)
    {
        if (!root.ContainsDirectives)
            return false;

        var typeBodySpans = new List<(int Start, int End)>();
        foreach (var decl in topLevelDecls)
        {
            if (decl is BaseTypeDeclarationSyntax typeDecl &&
                !typeDecl.OpenBraceToken.IsMissing &&
                !typeDecl.CloseBraceToken.IsMissing)
            {
                typeBodySpans.Add((typeDecl.OpenBraceToken.Span.End, typeDecl.CloseBraceToken.SpanStart));
            }
        }

        foreach (var trivia in root.DescendantTrivia())
        {
            if (!trivia.IsKind(SyntaxKind.DisabledTextTrivia))
                continue;

            var span = trivia.Span;
            var insideTypeBody = false;
            foreach (var (start, end) in typeBodySpans)
            {
                if (span.Start >= start && span.End <= end)
                {
                    insideTypeBody = true;
                    break;
                }
            }

            if (!insideTypeBody)
                return true;
        }

        return false;
    }

    private static CompilationUnitSyntax FilterCompilationUnit(
        CompilationUnitSyntax root,
        HashSet<MemberDeclarationSyntax> keepTypes,
        bool keepFileSingletons)
    {
        var headerDirectives = ExtractFileHeaderDirectives(root);
        var filteredMembers = FilterMembers(root.Members, keepTypes);
        var updated = root.WithMembers(filteredMembers);
        if (!keepFileSingletons)
        {
            updated = updated.WithAttributeLists(default);
            if (updated.Usings.Any(static u => !u.GlobalKeyword.IsKind(SyntaxKind.None)))
            {
                updated = updated.WithUsings(SyntaxFactory.List(
                    updated.Usings.Where(static u => u.GlobalKeyword.IsKind(SyntaxKind.None))));
            }
        }

        if (headerDirectives.Count > 0)
        {
            var firstToken = updated.GetFirstToken(includeZeroWidth: true);
            if (firstToken != default)
            {
                var missing = FilterMissingTrivia(firstToken.LeadingTrivia, headerDirectives);
                if (missing.Count > 0)
                {
                    var combined = SyntaxFactory.TriviaList(missing).AddRange(firstToken.LeadingTrivia);
                    updated = updated.ReplaceToken(firstToken, firstToken.WithLeadingTrivia(combined));
                }
            }
        }

        return updated;
    }

    private static List<SyntaxTrivia> ExtractFileHeaderDirectives(CompilationUnitSyntax root)
    {
        var result = new List<SyntaxTrivia>();
        if (!root.ContainsDirectives)
            return result;

        var firstToken = root.GetFirstToken(includeZeroWidth: true);
        if (firstToken == default)
            return result;

        foreach (var trivia in firstToken.LeadingTrivia)
        {
            if (trivia.IsKind(SyntaxKind.NullableDirectiveTrivia) ||
                trivia.IsKind(SyntaxKind.PragmaWarningDirectiveTrivia) ||
                trivia.IsKind(SyntaxKind.DefineDirectiveTrivia) ||
                trivia.IsKind(SyntaxKind.UndefDirectiveTrivia))
            {
                result.Add(trivia);
            }
        }

        return result;
    }

    private static List<SyntaxTrivia> FilterMissingTrivia(SyntaxTriviaList existing, List<SyntaxTrivia> required)
    {
        var missing = new List<SyntaxTrivia>();
        foreach (var req in required)
        {
            var found = false;
            foreach (var cur in existing)
            {
                if (cur.RawKind == req.RawKind && string.Equals(cur.ToFullString(), req.ToFullString(), StringComparison.Ordinal))
                {
                    found = true;
                    break;
                }
            }

            if (!found)
                missing.Add(req);
        }

        return missing;
    }

    private static SyntaxList<MemberDeclarationSyntax> FilterMembers(
        SyntaxList<MemberDeclarationSyntax> members,
        HashSet<MemberDeclarationSyntax> keepTypes)
    {
        var kept = new List<MemberDeclarationSyntax>();
        foreach (var member in members)
        {
            switch (member)
            {
                case BaseNamespaceDeclarationSyntax ns:
                    var nsMembers = FilterMembers(ns.Members, keepTypes);
                    if (nsMembers.Count > 0)
                        kept.Add(ns.WithMembers(nsMembers));
                    break;
                case BaseTypeDeclarationSyntax or DelegateDeclarationSyntax:
                    if (keepTypes.Contains(member))
                        kept.Add(member);
                    break;
            }
        }

        return SyntaxFactory.List(kept);
    }

    private static void DeleteStaleDefaultScripts(
        string defaultDestFile,
        IReadOnlyList<DisambiguatedScriptTarget> writtenTargets)
    {
        var fullDefault = Path.GetFullPath(defaultDestFile);
        var dir = Path.GetDirectoryName(fullDefault);
        if (string.IsNullOrEmpty(dir) || !Directory.Exists(dir))
            return;

        var staleNames = new HashSet<string>(StringComparer.Ordinal)
        {
            Path.GetFileName(fullDefault),
        };
        foreach (var target in writtenTargets)
            staleNames.Add(Path.GetFileName(target.DestPath));

        foreach (var candidate in Directory.EnumerateFiles(dir, "*", SearchOption.TopDirectoryOnly))
        {
            var candidateName = Path.GetFileName(candidate);
            if (!candidateName.EndsWith(".cs", StringComparison.OrdinalIgnoreCase))
                continue;

            var matched = staleNames.Contains(candidateName) ||
                          (OperatingSystem.IsWindows() &&
                           staleNames.Any(n => string.Equals(n, candidateName, StringComparison.OrdinalIgnoreCase)));
            if (!matched)
                continue;

            var fullCandidate = Path.GetFullPath(candidate);
            if (File.Exists(fullCandidate))
                File.Delete(fullCandidate);
            var meta = $"{fullCandidate}.meta";
            if (File.Exists(meta))
                File.Delete(meta);
        }
    }
}
