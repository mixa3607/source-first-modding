using System.Text;
using System.Xml.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.Extensions.Logging;
using Sfm.Tools.Services.Roslyn;

namespace Sfm.Tools.Commands.Polish;

internal sealed record LoadedProject(
    string ProjectPath,
    string ProjectDir,
    CSharpParseOptions ParseOptions,
    CSharpCompilation Compilation,
    Dictionary<string, SyntaxTree> TreesByFullPath);

internal static class ProjectLoader
{
    public static LoadedProject Load(string projectPath, ILogger logger)
    {
        var fullProjectPath = Path.GetFullPath(projectPath);
        if (!File.Exists(fullProjectPath))
            throw new FileNotFoundException($"Project file not found: {fullProjectPath}", fullProjectPath);

        var projectDir = Path.GetDirectoryName(fullProjectPath)!;
        var doc = XDocument.Load(fullProjectPath);

        string? FindProperty(string name) =>
            doc.Descendants()
                .FirstOrDefault(e => string.Equals(e.Name.LocalName, name, StringComparison.OrdinalIgnoreCase))
                ?.Value.Trim();

        var assemblyName = FindProperty("AssemblyName");
        if (string.IsNullOrWhiteSpace(assemblyName))
            assemblyName = Path.GetFileNameWithoutExtension(fullProjectPath);

        var allowUnsafe = string.Equals(FindProperty("AllowUnsafeBlocks"), "true", StringComparison.OrdinalIgnoreCase);
        var checkOverflow = string.Equals(FindProperty("CheckForOverflowUnderflow"), "true", StringComparison.OrdinalIgnoreCase);
        var langVersion = ParseLanguageVersion(FindProperty("LangVersion"));
        var defineConstants = (FindProperty("DefineConstants") ?? "")
            .Split([';', ',', ' ',], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

        var parseOptions = new CSharpParseOptions(langVersion, preprocessorSymbols: defineConstants);

        var references = new List<MetadataReference>();
        var loadedPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var bclPath in RoslynReferenceLoader.ResolveBclReferenceAssemblies())
        {
            var full = Path.GetFullPath(bclPath);
            if (loadedPaths.Add(full))
                references.Add(MetadataReference.CreateFromFile(full));
        }

        foreach (var hintEl in doc.Descendants().Where(e =>
                     string.Equals(e.Name.LocalName, "HintPath", StringComparison.OrdinalIgnoreCase)))
        {
            var rawHint = hintEl.Value.Trim().Replace('\\', Path.DirectorySeparatorChar);
            if (string.IsNullOrEmpty(rawHint))
                continue;

            var full = Path.GetFullPath(Path.Combine(projectDir, rawHint));
            if (!File.Exists(full))
                throw new FileNotFoundException($"Referenced assembly not found: {full}", full);

            if (loadedPaths.Add(full))
                references.Add(RoslynReferenceLoader.LoadPatchedProjectReference(full));
        }

        var utf8NoBom = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);
        var csFiles = RoslynReferenceLoader.EnumerateCSharpFiles(projectDir);
        var parsed = new SyntaxTree[csFiles.Count];
        Parallel.For(0, csFiles.Count, i =>
        {
            var filePath = csFiles[i];
            var text = File.ReadAllText(filePath, Encoding.UTF8);
            parsed[i] = CSharpSyntaxTree.ParseText(text, parseOptions, path: filePath, encoding: utf8NoBom);
        });

        var treesByPath = new Dictionary<string, SyntaxTree>(csFiles.Count, StringComparer.Ordinal);
        for (var i = 0; i < csFiles.Count; i++)
            treesByPath[csFiles[i]] = parsed[i];

        var compilationOptions = new CSharpCompilationOptions(
            OutputKind.DynamicallyLinkedLibrary,
            optimizationLevel: OptimizationLevel.Release,
            allowUnsafe: allowUnsafe,
            checkOverflow: checkOverflow,
            deterministic: true,
            concurrentBuild: true,
            assemblyIdentityComparer: DesktopAssemblyIdentityComparer.Default);

        var compilation = CSharpCompilation.Create(
            assemblyName,
            parsed,
            references,
            compilationOptions);

        logger.LogDebug(
            "Loaded {AssemblyName}: {FileCount} source files, {RefCount} references",
            assemblyName, csFiles.Count, references.Count);

        return new LoadedProject(fullProjectPath, projectDir, parseOptions, compilation, treesByPath);
    }

    private static LanguageVersion ParseLanguageVersion(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return LanguageVersion.CSharp14;
        return LanguageVersionFacts.TryParse(raw, out var version) ? version : LanguageVersion.CSharp14;
    }
}
