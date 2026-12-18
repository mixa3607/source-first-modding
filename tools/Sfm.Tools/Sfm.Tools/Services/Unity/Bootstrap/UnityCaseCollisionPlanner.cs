using System.Text.RegularExpressions;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Sfm.Common.Services;

namespace Sfm.Tools.Services.Unity.Bootstrap;

public sealed record CaseCollisionRemap(
    string SrcRel,
    string DestRel);

public sealed record CaseCollisionPlan(
    List<CaseCollisionRemap> Remaps);

public interface IUnityCaseCollisionPlanner
{
    CaseCollisionPlan PlanRemaps(string srcDir, IReadOnlyList<Regex>? excludeMatchers = null);
}

public sealed class UnityCaseCollisionPlanner : IUnityCaseCollisionPlanner
{
    public CaseCollisionPlan PlanRemaps(string srcDir, IReadOnlyList<Regex>? excludeMatchers = null)
    {
        if (!Directory.Exists(srcDir))
            return new CaseCollisionPlan([]);

        var matchers = excludeMatchers ?? [];
        var assetGroups = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        var occupiedLower = new HashSet<string>(StringComparer.Ordinal);

        foreach (var filePath in Directory.EnumerateFiles(srcDir, "*", SearchOption.AllDirectories))
        {
            var rel = PathSafety.GetRelativeUnixPath(srcDir, filePath);
            if (rel.EndsWith(".meta", StringComparison.OrdinalIgnoreCase))
                continue;

            if (UnityBootstrapGlob.IsExcluded(rel, matchers))
                continue;

            var lower = rel.ToLowerInvariant();
            occupiedLower.Add(lower);
            if (!assetGroups.TryGetValue(lower, out var group))
            {
                group = [];
                assetGroups[lower] = group;
            }

            group.Add(rel);
        }

        var remaps = new List<CaseCollisionRemap>();
        foreach (var key in assetGroups.Where(kv => kv.Value.Count > 1).Select(kv => kv.Key).OrderBy(k => k, StringComparer.Ordinal))
        {
            var ranked = RankCollidingPaths(srcDir, assetGroups[key]);
            foreach (var srcRel in ranked.Skip(1))
            {
                var destRel = AllocateDisambiguatedRel(srcRel, occupiedLower);
                remaps.Add(new CaseCollisionRemap(srcRel, destRel));
            }
        }

        return new CaseCollisionPlan(remaps);
    }

    private static List<string> RankCollidingPaths(string srcDir, List<string> paths)
    {
        if (!paths.All(p => p.EndsWith(".cs", StringComparison.OrdinalIgnoreCase)))
            return paths.OrderBy(p => p, StringComparer.Ordinal).ToList();

        return paths
            .Select(rel => (Rel: rel, Priority: CsKeepPriority(srcDir, rel)))
            .OrderBy(x => x.Priority)
            .ThenBy(x => x.Rel, StringComparer.Ordinal)
            .Select(x => x.Rel)
            .ToList();
    }

    private static int CsKeepPriority(string srcDir, string relPosix)
    {
        var fileName = relPosix[(relPosix.LastIndexOf('/') + 1)..];
        var (stem, _) = SplitStemAndExt(fileName);
        var fullPath = Path.Combine(srcDir, relPosix.Replace('/', Path.DirectorySeparatorChar));
        var root = CSharpSyntaxTree.ParseText(File.ReadAllText(fullPath)).GetCompilationUnitRoot();

        var exactTypeFound = false;
        foreach (var typeDecl in EnumerateTopLevelTypes(root.Members))
        {
            if (!string.Equals(typeDecl.Identifier.ValueText, stem, StringComparison.Ordinal))
                continue;

            exactTypeFound = true;
            if (typeDecl is ClassDeclarationSyntax { BaseList: not null } classDecl)
            {
                foreach (var baseType in classDecl.BaseList.Types)
                {
                    if (ExtractBaseTypeShortName(baseType.Type) is "MonoBehaviour" or "ScriptableObject")
                        return 0;
                }
            }
        }

        return exactTypeFound ? 1 : 2;
    }

    private static IEnumerable<BaseTypeDeclarationSyntax> EnumerateTopLevelTypes(IEnumerable<MemberDeclarationSyntax> members)
    {
        foreach (var member in members)
        {
            if (member is BaseTypeDeclarationSyntax typeDecl)
            {
                yield return typeDecl;
            }
            else if (member is BaseNamespaceDeclarationSyntax ns)
            {
                foreach (var inner in EnumerateTopLevelTypes(ns.Members))
                    yield return inner;
            }
        }
    }

    private static string? ExtractBaseTypeShortName(TypeSyntax typeSyntax) =>
        typeSyntax switch
        {
            IdentifierNameSyntax id => id.Identifier.ValueText,
            GenericNameSyntax generic => generic.Identifier.ValueText,
            QualifiedNameSyntax qualified => ExtractBaseTypeShortName(qualified.Right),
            AliasQualifiedNameSyntax alias => alias.Name.Identifier.ValueText,
            _ => null,
        };

    private static (string Stem, string Ext) SplitStemAndExt(string fileName)
    {
        var dot = fileName.LastIndexOf('.');
        return dot <= 0 ? (fileName, "") : (fileName[..dot], fileName[dot..]);
    }

    private static string AllocateDisambiguatedRel(string relPosix, HashSet<string> occupiedLower)
    {
        var slash = relPosix.LastIndexOf('/');
        var dirPrefix = slash >= 0 ? relPosix[..(slash + 1)] : "";
        var fileName = slash >= 0 ? relPosix[(slash + 1)..] : relPosix;
        var (stem, ext) = SplitStemAndExt(fileName);

        for (var index = 2;; index++)
        {
            var candidate = $"{dirPrefix}{stem}__case{index}{ext}";
            if (occupiedLower.Add(candidate.ToLowerInvariant()))
                return candidate;
        }
    }
}
