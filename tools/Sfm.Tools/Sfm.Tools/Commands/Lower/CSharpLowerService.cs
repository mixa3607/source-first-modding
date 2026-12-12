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
    string TargetLanguageVersion,
    int FilesProcessed,
    int FilesModified,
    int SyntaxErrors,
    int? SemanticErrors,
    Dictionary<string, int> Rewrites,
    List<string> SampleErrors);

internal sealed class CSharpLowerService(ILogger<CSharpLowerService> logger)
{
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    private static readonly ISyntaxLoweringPass[] AllPasses =
    [
        new FieldKeywordAutoPropertyPass(),
        new PrimaryConstructorPass(),
        new FileScopedNamespacePass(),
    ];

    private readonly ILogger<CSharpLowerService> _logger = logger;

    public static LanguageVersion ParseTargetLanguageVersion(string langVersion)
    {
        if (string.IsNullOrWhiteSpace(langVersion) ||
            !LanguageVersionFacts.TryParse(langVersion.Trim(), out var parsed) ||
            parsed is LanguageVersion.Default or LanguageVersion.Latest or LanguageVersion.LatestMajor or LanguageVersion.Preview)
        {
            throw new ArgumentException(
                $"Invalid or non-concrete C# language version '{langVersion}'. Specify an explicit version such as '8.0' or '9.0'.",
                nameof(langVersion));
        }

        return parsed;
    }

    public LowerResult Lower(
        string inputDir,
        string outputDir,
        string langVersion,
        string? dummyDllDir,
        string? assemblyName = null)
    {
        var targetVersion = ParseTargetLanguageVersion(langVersion);
        var fullInput = Path.GetFullPath(inputDir);
        var fullOutput = Path.GetFullPath(outputDir);
        if (!Directory.Exists(fullInput))
            throw new DirectoryNotFoundException($"Input directory not found: '{fullInput}'.");

        var resolvedAssemblyName = string.IsNullOrWhiteSpace(assemblyName)
            ? "Assembly-CSharp"
            : assemblyName.Trim();

        var activePasses = AllPasses
            .Where(p => p.IntroducedIn > targetVersion)
            .OrderByDescending(p => p.IntroducedIn)
            .ToArray();

        var csFiles = EnumerateSourceFiles(fullInput);
        var parseLatest = CSharpParseOptions.Default.WithLanguageVersion(LanguageVersion.CSharp14);
        var parseTarget = CSharpParseOptions.Default.WithLanguageVersion(targetVersion);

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
            var tree = CSharpSyntaxTree.ParseText(text, parseLatest, path: rel);
            var nextRoot = (CompilationUnitSyntax)tree.GetRoot();

            foreach (var pass in activePasses)
                nextRoot = pass.Apply(nextRoot, stats);

            var nextText = nextRoot.ToFullString();

            if (!string.Equals(text, nextText, StringComparison.Ordinal))
                rewrittenCount++;

            var destPath = Path.GetFullPath(Path.Combine(fullOutput, rel));
            if (!destPath.StartsWith(fullOutputWithSep, StringComparison.Ordinal))
                throw new InvalidDataException($"Destination path escapes output directory: '{destPath}'.");

            Directory.CreateDirectory(Path.GetDirectoryName(destPath)!);
            if (!File.Exists(destPath) || !string.Equals(File.ReadAllText(destPath, Encoding.UTF8), nextText, StringComparison.Ordinal))
                File.WriteAllText(destPath, nextText, Utf8NoBom);

            loweredTrees.Add(CSharpSyntaxTree.ParseText(nextText, parseTarget, path: rel));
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
                "System.dll",
            };
            foreach (var dll in Directory.EnumerateFiles(fullDummyDir, "*.dll").OrderBy(p => p, StringComparer.Ordinal))
            {
                var name = Path.GetFileName(dll);
                if (dummySkip.Contains(name) || name.StartsWith("System.", StringComparison.OrdinalIgnoreCase))
                    continue;

                var module = ModuleDefinition.FromFile(dll);
                var patched = CandidateCompiler.RestoreMissingDefaultMembers(module);
                patched |= CandidateCompiler.NormalizeBclAssemblyReferences(module);
                if (string.Equals(name, "UnityEngine.CoreModule.dll", StringComparison.OrdinalIgnoreCase))
                    patched |= CandidateCompiler.RestoreStrippedAttributePropertyGetters(module);

                if (patched)
                {
                    using var ms = new MemoryStream();
                    module.Write(ms);
                    refs.Add(MetadataReference.CreateFromImage(ms.ToArray()));
                    continue;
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
        var displayVersion = targetVersion.ToDisplayString();
        _logger.LogInformation(
            "Lowered {Files} C# files ({Modified} modified, {SyntaxErrors} C# {LangVersion} syntax errors) to {OutputDir}",
            csFiles.Count, rewrittenCount, syntaxErrors.Length, displayVersion, fullOutput);

        return new LowerResult(
            passed,
            displayVersion,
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
}
