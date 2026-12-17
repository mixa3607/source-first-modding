using System.Text.RegularExpressions;
using JetBrains.Annotations;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Sfm.Tools.Services.Unity.Bootstrap;

[UsedImplicitly(ImplicitUseTargetFlags.WithMembers)]
public sealed record CaseCollisionRemap(
    string SrcRel,
    string DestRel,
    bool HasMeta,
    bool InResources);

public sealed record CaseCollisionPlan(
    List<CaseCollisionRemap> Remaps,
    List<string> RsyncExcludes);

public interface IUnityCaseCollisionPlanner
{
    CaseCollisionPlan PlanRemaps(string srcDir, IReadOnlyList<Regex>? excludeMatchers = null);
    int ApplyRemaps(string srcDir, string destDir, IReadOnlyList<CaseCollisionRemap> remaps, bool dryRun);
    void CopyFileIfChanged(string srcPath, string destPath);
}

public sealed partial class UnityCaseCollisionPlanner : IUnityCaseCollisionPlanner
{
    [GeneratedRegex(@"[\\*?\[\]]")]
    private static partial Regex RsyncWildcardRegex();

    public static string EscapeRsyncLiteralPattern(string relPosix) =>
        "/" + RsyncWildcardRegex().Replace(relPosix, @"\$&");

    public CaseCollisionPlan PlanRemaps(string srcDir, IReadOnlyList<Regex>? excludeMatchers = null)
    {
        if (!Directory.Exists(srcDir))
            return new CaseCollisionPlan([], []);

        var matchers = excludeMatchers ?? [];
        var metaPaths = new HashSet<string>(StringComparer.Ordinal);
        var assetGroups = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        var occupiedLower = new HashSet<string>(StringComparer.Ordinal);

        foreach (var filePath in Directory.EnumerateFiles(srcDir, "*", SearchOption.AllDirectories))
        {
            var rel = PathSafety.GetRelativeUnixPath(srcDir, filePath);
            if (rel.EndsWith(".meta", StringComparison.OrdinalIgnoreCase))
            {
                metaPaths.Add(rel);
                continue;
            }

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

        var collidingKeys = assetGroups
            .Where(kv => kv.Value.Count > 1)
            .Select(kv => kv.Key)
            .OrderBy(k => k, StringComparer.Ordinal)
            .ToList();

        var remaps = new List<CaseCollisionRemap>();
        var rsyncExcludes = new List<string>();

        foreach (var key in collidingKeys)
        {
            var ranked = RankCollidingPaths(srcDir, assetGroups[key]);
            foreach (var srcRel in ranked.Skip(1))
            {
                var destRel = AllocateDisambiguatedRel(srcRel, occupiedLower);
                var hasMeta = metaPaths.Contains($"{srcRel}.meta");
                remaps.Add(new CaseCollisionRemap(srcRel, destRel, hasMeta, IsUnderResources(srcRel)));
                rsyncExcludes.Add(EscapeRsyncLiteralPattern(srcRel));
                if (hasMeta)
                    rsyncExcludes.Add(EscapeRsyncLiteralPattern($"{srcRel}.meta"));
            }
        }

        return new CaseCollisionPlan(remaps, rsyncExcludes);
    }

    public int ApplyRemaps(string srcDir, string destDir, IReadOnlyList<CaseCollisionRemap> remaps, bool dryRun)
    {
        if (dryRun) return remaps.Count;
        foreach (var remap in remaps)
        {
            CopyFileIfChanged(
                Path.Combine(srcDir, remap.SrcRel.Replace('/', Path.DirectorySeparatorChar)),
                Path.Combine(destDir, remap.DestRel.Replace('/', Path.DirectorySeparatorChar)));
            if (remap.HasMeta)
            {
                CopyFileIfChanged(
                    Path.Combine(srcDir, $"{remap.SrcRel}.meta".Replace('/', Path.DirectorySeparatorChar)),
                    Path.Combine(destDir, $"{remap.DestRel}.meta".Replace('/', Path.DirectorySeparatorChar)));
            }
        }

        return remaps.Count;
    }

    public void CopyFileIfChanged(string srcPath, string destPath)
    {
        if (File.Exists(destPath))
        {
            var srcInfo = new FileInfo(srcPath);
            var destInfo = new FileInfo(destPath);
            if (srcInfo.Length == destInfo.Length &&
                File.ReadAllBytes(srcPath).AsSpan().SequenceEqual(File.ReadAllBytes(destPath)))
            {
                return;
            }
        }

        var dir = Path.GetDirectoryName(destPath);
        if (!string.IsNullOrEmpty(dir))
            Directory.CreateDirectory(dir);
        File.Copy(srcPath, destPath, overwrite: true);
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
        try
        {
            var fullPath = Path.Combine(srcDir, relPosix.Replace('/', Path.DirectorySeparatorChar));
            var tree = CSharpSyntaxTree.ParseText(File.ReadAllText(fullPath));
            var root = tree.GetCompilationUnitRoot();

            var exactTypeFound = false;
            foreach (var typeDecl in root.DescendantNodes().OfType<BaseTypeDeclarationSyntax>())
            {
                if (!string.Equals(typeDecl.Identifier.ValueText, stem, StringComparison.Ordinal))
                    continue;

                exactTypeFound = true;
                if (typeDecl is ClassDeclarationSyntax classDecl && classDecl.BaseList is not null)
                {
                    foreach (var baseType in classDecl.BaseList.Types)
                    {
                        var baseName = ExtractBaseTypeShortName(baseType.Type);
                        if (baseName is "MonoBehaviour" or "ScriptableObject")
                            return 0;
                    }
                }
            }

            if (exactTypeFound)
                return 1;
        }
        catch
        {
            // Fall back to deterministic ordinal ordering if unreadable.
        }

        return 2;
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
            var lower = candidate.ToLowerInvariant();
            if (occupiedLower.Add(lower))
                return candidate;
        }
    }

    private static bool IsUnderResources(string relPosix)
    {
        var lower = relPosix.ToLowerInvariant();
        return lower.StartsWith("resources/", StringComparison.Ordinal) ||
               lower.Contains("/resources/", StringComparison.Ordinal);
    }
}
