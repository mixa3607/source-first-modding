using System.Text;
using System.Xml.Linq;
using AsmResolver.DotNet;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.Extensions.Logging;
using Sfm.Tools.Commands.Reconstruction.Verification;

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

        foreach (var bclPath in ResolveBclReferenceAssemblies())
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
            {
                var module = ModuleDefinition.FromFile(full);
                var patched = CandidateCompiler.RestoreMissingDefaultMembers(module);
                patched |= CandidateCompiler.NormalizeBclAssemblyReferences(module);
                if (string.Equals(Path.GetFileName(full), "UnityEngine.CoreModule.dll", StringComparison.OrdinalIgnoreCase))
                    patched |= CandidateCompiler.RestoreStrippedAttributePropertyGetters(module);

                if (patched)
                {
                    using var ms = new MemoryStream();
                    module.Write(ms);
                    references.Add(MetadataReference.CreateFromImage(ms.ToArray()));
                    continue;
                }

                references.Add(MetadataReference.CreateFromFile(full));
            }
        }

        var utf8NoBom = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);
        var csFiles = EnumerateSourceFiles(projectDir);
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

    private static List<string> EnumerateSourceFiles(string projectDir)
    {
        var files = new List<string>();
        var stack = new Stack<string>();
        stack.Push(projectDir);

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
            var dotnetRoot = FindDotnetRoot(runtimeAssemblyDir);
            if (dotnetRoot is not null)
            {
                var refPackParent = Path.Combine(dotnetRoot, "packs", "Microsoft.NETCore.App.Ref");
                if (Directory.Exists(refPackParent))
                {
                    var net10Dirs = Directory.EnumerateDirectories(refPackParent)
                        .OrderByDescending(d => Path.GetFileName(d), StringComparer.Ordinal)
                        .Select(d => Path.Combine(d, "ref", "net10.0"))
                        .Where(Directory.Exists)
                        .ToList();

                    if (net10Dirs.Count > 0)
                        return Directory.EnumerateFiles(net10Dirs[0], "*.dll").OrderBy(p => p, StringComparer.Ordinal).ToList();
                }
            }
        }

        var tpa = AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES") as string;
        if (!string.IsNullOrEmpty(tpa))
        {
            return tpa.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries)
                .Where(File.Exists)
                .OrderBy(p => p, StringComparer.Ordinal)
                .ToList();
        }

        throw new InvalidOperationException("Unable to locate .NET BCL reference assemblies.");
    }

    private static string? FindDotnetRoot(string startDir)
    {
        var current = new DirectoryInfo(startDir);
        while (current is not null)
        {
            if (Directory.Exists(Path.Combine(current.FullName, "packs")))
                return current.FullName;
            current = current.Parent;
        }

        return null;
    }
}
