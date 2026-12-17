using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.Extensions.Logging;
using Sfm.Tools.Services.Unity.Yaml;

namespace Sfm.Tools.Services.Unity.Project;

public sealed record IndexedScript(string Guid, string FilePath, bool StemMatchesType);

public interface IUnityScriptIndexer
{
    Dictionary<string, string> CollectTargetDllGuids(
        IReadOnlyList<string> dllMetaPaths,
        IReadOnlyList<string> dllMetaDirs,
        IReadOnlyList<string> excludeDlls);

    void IndexCSharpFile(string filePath, string guid, Dictionary<long, IndexedScript> scriptByFileId);
}

internal sealed class UnityScriptIndexer(ILogger<UnityScriptIndexer> logger) : IUnityScriptIndexer
{
    private readonly ILogger<UnityScriptIndexer> _logger = logger;

    public Dictionary<string, string> CollectTargetDllGuids(
        IReadOnlyList<string> dllMetaPaths,
        IReadOnlyList<string> dllMetaDirs,
        IReadOnlyList<string> excludeDlls)
    {
        var excluded = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var raw in excludeDlls)
        {
            var trimmed = raw.Trim();
            if (string.IsNullOrEmpty(trimmed))
                continue;
            excluded.Add(trimmed.EndsWith(".dll", StringComparison.OrdinalIgnoreCase) ? trimmed : trimmed + ".dll");
        }

        var dllNameByGuid = new Dictionary<string, string>(StringComparer.Ordinal);

        void AddMetaFile(string metaPath)
        {
            var fullMeta = Path.GetFullPath(metaPath);
            if (!File.Exists(fullMeta))
                throw new FileNotFoundException($"DLL .meta file not found: '{fullMeta}'.", fullMeta);

            var fileName = Path.GetFileName(fullMeta);
            var dllName = fileName.EndsWith(".meta", StringComparison.OrdinalIgnoreCase)
                ? fileName[..^".meta".Length]
                : fileName;

            if (excluded.Contains(dllName))
                return;

            var guid = UnityMetaFileHelper.TryReadGuid(fullMeta)
                       ?? throw new InvalidDataException($"Could not read 'guid:' from '{fullMeta}'.");

            dllNameByGuid[guid] = dllName;
        }

        foreach (var meta in dllMetaPaths)
            AddMetaFile(meta);

        foreach (var rawDir in dllMetaDirs)
        {
            var fullDir = Path.GetFullPath(rawDir);
            if (!Directory.Exists(fullDir))
                throw new DirectoryNotFoundException($"DLL .meta directory not found: '{fullDir}'.");

            foreach (var meta in Directory.EnumerateFiles(fullDir, "*.dll.meta", SearchOption.AllDirectories)
                         .OrderBy(p => p, StringComparer.Ordinal))
            {
                AddMetaFile(meta);
            }
        }

        return dllNameByGuid;
    }

    public void IndexCSharpFile(string filePath, string guid, Dictionary<long, IndexedScript> scriptByFileId)
    {
        var stem = Path.GetFileNameWithoutExtension(filePath);
        var src = File.ReadAllText(filePath, Encoding.UTF8);
        var parseOptions = CSharpParseOptions.Default.WithLanguageVersion(LanguageVersion.Preview);
        var tree = CSharpSyntaxTree.ParseText(src, parseOptions);
        var root = tree.GetRoot();
        var topLevelClasses = GetTopLevelClasses(root);

        if (topLevelClasses.Count == 0 && src.Contains("#if", StringComparison.Ordinal))
        {
            var symbols = ExtractDirectiveSymbols(root);
            if (symbols.Count > 0)
            {
                tree = CSharpSyntaxTree.ParseText(src, parseOptions.WithPreprocessorSymbols(symbols));
                root = tree.GetRoot();
                topLevelClasses = GetTopLevelClasses(root);
            }
        }

        foreach (var typeDecl in topLevelClasses)
        {
            var ns = GetNamespace(typeDecl);
            var typeName = typeDecl.Identifier.ValueText;
            var fid = UnityMonoScriptId.ComputeDllFileId(ns, typeName);
            var stemMatches = string.Equals(stem, typeName, StringComparison.Ordinal);
            var candidate = new IndexedScript(guid, filePath, stemMatches);

            if (!scriptByFileId.TryGetValue(fid, out var existing))
            {
                scriptByFileId[fid] = candidate;
            }
            else if (candidate.StemMatchesType && !existing.StemMatchesType)
            {
                scriptByFileId[fid] = candidate;
            }
            else if (!string.Equals(existing.Guid, candidate.Guid, StringComparison.Ordinal) &&
                     candidate.StemMatchesType == existing.StemMatchesType)
            {
                _logger.LogDebug(
                    "Duplicate MonoScript fileID {FileId} for '{Ns}.{Type}': keeping '{Existing}' over '{Candidate}'",
                    fid, ns, typeName, existing.FilePath, candidate.FilePath);
            }
        }
    }

    private static List<ClassDeclarationSyntax> GetTopLevelClasses(SyntaxNode root) =>
        root.DescendantNodes()
            .OfType<ClassDeclarationSyntax>()
            .Where(typeDecl => typeDecl.Parent is CompilationUnitSyntax or BaseNamespaceDeclarationSyntax)
            .ToList();

    private static HashSet<string> ExtractDirectiveSymbols(SyntaxNode root)
    {
        var symbols = new HashSet<string>(StringComparer.Ordinal);
        foreach (var directive in root.DescendantNodes(descendIntoTrivia: true)
                     .OfType<BranchingDirectiveTriviaSyntax>())
        {
            foreach (var id in directive.DescendantNodes().OfType<IdentifierNameSyntax>())
            {
                if (id.Parent is PrefixUnaryExpressionSyntax { RawKind: (int)SyntaxKind.LogicalNotExpression, })
                    continue;
                symbols.Add(id.Identifier.ValueText);
            }
        }

        return symbols;
    }

    private static string GetNamespace(ClassDeclarationSyntax typeDecl)
    {
        var parts = new Stack<string>();
        var current = typeDecl.Parent;
        while (current is not null)
        {
            if (current is BaseNamespaceDeclarationSyntax nsDecl)
                parts.Push(nsDecl.Name.ToString());
            current = current.Parent;
        }

        return parts.Count == 0 ? "" : string.Join('.', parts);
    }
}
