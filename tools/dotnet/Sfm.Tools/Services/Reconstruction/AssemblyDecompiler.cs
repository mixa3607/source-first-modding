using System.Xml.Linq;
using ICSharpCode.Decompiler;
using ICSharpCode.Decompiler.CSharp.ProjectDecompiler;
using ICSharpCode.Decompiler.Metadata;
using JetBrains.Annotations;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.Extensions.Logging;
using Sfm.Common.Services;
using DecompilerLanguageVersion = ICSharpCode.Decompiler.CSharp.LanguageVersion;

namespace Sfm.Tools.Services.Reconstruction;

[UsedImplicitly(ImplicitUseTargetFlags.WithMembers)]
public sealed record DecompiledAssemblySummary(
    string Assembly,
    string ProjectPath,
    int SourceFiles,
    int DecompilationErrors);

[UsedImplicitly(ImplicitUseTargetFlags.WithMembers)]
public sealed record DecompileSummary(
    string InputDir,
    string OutputDir,
    string LanguageVersion,
    int AssembliesDecompiled,
    int TotalSourceFiles,
    int TotalDecompilationErrors,
    List<DecompiledAssemblySummary> Assemblies);

public sealed class AssemblyDecompiler(ILogger<AssemblyDecompiler> logger)
{
    private readonly ILogger<AssemblyDecompiler> _logger = logger;

    public static LanguageVersion ParseRoslynLanguageVersion(string? raw, LanguageVersion fallback = LanguageVersion.CSharp9)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return fallback;

        if (!LanguageVersionFacts.TryParse(raw.Trim(), out var parsed))
        {
            throw new ArgumentException(
                $"Unsupported C# language version '{raw}'. Specify a version such as '8.0' or '9.0'.",
                nameof(raw));
        }

        return parsed;
    }

    public static DecompilerLanguageVersion ToDecompilerLanguageVersion(LanguageVersion version) => version switch
    {
        LanguageVersion.CSharp1 => DecompilerLanguageVersion.CSharp1,
        LanguageVersion.CSharp2 => DecompilerLanguageVersion.CSharp2,
        LanguageVersion.CSharp3 => DecompilerLanguageVersion.CSharp3,
        LanguageVersion.CSharp4 => DecompilerLanguageVersion.CSharp4,
        LanguageVersion.CSharp5 => DecompilerLanguageVersion.CSharp5,
        LanguageVersion.CSharp6 => DecompilerLanguageVersion.CSharp6,
        LanguageVersion.CSharp7 => DecompilerLanguageVersion.CSharp7,
        LanguageVersion.CSharp7_1 => DecompilerLanguageVersion.CSharp7_1,
        LanguageVersion.CSharp7_2 => DecompilerLanguageVersion.CSharp7_2,
        LanguageVersion.CSharp7_3 => DecompilerLanguageVersion.CSharp7_3,
        LanguageVersion.CSharp8 => DecompilerLanguageVersion.CSharp8_0,
        LanguageVersion.CSharp9 => DecompilerLanguageVersion.CSharp9_0,
        LanguageVersion.CSharp10 => DecompilerLanguageVersion.CSharp10_0,
        LanguageVersion.CSharp11 => DecompilerLanguageVersion.CSharp11_0,
        LanguageVersion.CSharp12 => DecompilerLanguageVersion.CSharp12_0,
        LanguageVersion.CSharp13 => DecompilerLanguageVersion.CSharp13_0,
        _ => DecompilerLanguageVersion.Latest,
    };

    public DecompileSummary DecompileDirectory(
        string inputDir,
        string outputDir,
        IReadOnlyList<string> referenceDirs,
        LanguageVersion langVersion,
        string? targetFramework = null,
        bool forceLibrary = false,
        string? hintBaseDir = null)
    {
        var fullInputDir = Path.GetFullPath(inputDir);
        if (!Directory.Exists(fullInputDir))
            throw new DirectoryNotFoundException($"Input assembly directory not found: '{fullInputDir}'.");

        var fullOutputDir = Path.GetFullPath(outputDir);
        Directory.CreateDirectory(fullOutputDir);

        var fullRefDirs = referenceDirs
            .Where(d => !string.IsNullOrWhiteSpace(d))
            .Select(Path.GetFullPath)
            .Distinct(StringComparer.Ordinal)
            .ToList();

        var fullHintBaseDir = string.IsNullOrWhiteSpace(hintBaseDir) ? null : Path.GetFullPath(hintBaseDir);
        var decompilerLangVersion = ToDecompilerLanguageVersion(langVersion);
        var displayLangVersion = langVersion.ToDisplayString();

        var dllPaths = Directory.EnumerateFiles(fullInputDir, "*.dll")
            .OrderBy(Path.GetFileName, StringComparer.Ordinal)
            .ToList();

        if (dllPaths.Count == 0)
            throw new InvalidDataException($"No '*.dll' assemblies found in '{fullInputDir}'.");

        var summaries = new List<DecompiledAssemblySummary>(dllPaths.Count);
        var totalSourceFiles = 0;
        var totalErrors = 0;

        foreach (var dllPath in dllPaths)
        {
            var asmName = Path.GetFileNameWithoutExtension(dllPath);
            var asmOutDir = Path.Combine(fullOutputDir, asmName);
            Directory.CreateDirectory(asmOutDir);
            var csprojPath = Path.Combine(asmOutDir, $"{asmName}.csproj");

            var errorCount = DecompileSingleAssembly(
                dllPath, asmOutDir, csprojPath, fullRefDirs, decompilerLangVersion);

            NormalizeProjectFile(
                csprojPath,
                asmOutDir,
                displayLangVersion,
                targetFramework,
                forceLibrary,
                fullHintBaseDir is null ? null : Path.Combine(fullHintBaseDir, asmName));

            var sourceFileCount = Directory.EnumerateFiles(asmOutDir, "*.cs", SearchOption.AllDirectories).Count();
            totalSourceFiles += sourceFileCount;
            totalErrors += errorCount;
            summaries.Add(new DecompiledAssemblySummary(asmName, csprojPath, sourceFileCount, errorCount));

            if (errorCount > 0)
            {
                _logger.LogWarning(
                    "Decompiled {Assembly}: {Files} source files ({Errors} inline decompilation errors)",
                    asmName, sourceFileCount, errorCount);
            }
            else
            {
                _logger.LogDebug("Decompiled {Assembly}: {Files} source files", asmName, sourceFileCount);
            }
        }

        _logger.LogInformation(
            "Decompiled {Count} assemblies ({Files} files, {Errors} inline errors) at C# {LangVersion} into {OutputDir}",
            summaries.Count, totalSourceFiles, totalErrors, displayLangVersion, fullOutputDir);

        return new DecompileSummary(
            fullInputDir,
            fullOutputDir,
            displayLangVersion,
            summaries.Count,
            totalSourceFiles,
            totalErrors,
            summaries);
    }

    private int DecompileSingleAssembly(
        string dllPath,
        string asmOutDir,
        string csprojPath,
        List<string> refDirs,
        DecompilerLanguageVersion langVersion)
    {
        using var module = new PEFile(dllPath);
        var resolver = new UniversalAssemblyResolver(
            dllPath,
            throwOnError: false,
            targetFramework: module.Metadata.DetectTargetFrameworkId());

        foreach (var refDir in refDirs)
            resolver.AddSearchDirectory(refDir);

        var settings = new DecompilerSettings(langVersion)
        {
            UseNestedDirectoriesForNamespaces = true,
            ThrowOnAssemblyResolveErrors = false,
            UseSdkStyleProjectFormat = WholeProjectDecompiler.CanUseSdkStyleProjectFormat(module),
        };

        var decompiler = new WholeProjectDecompiler(
            settings,
            assemblyResolver: resolver,
            projectWriter: null,
            assemblyReferenceClassifier: resolver,
            debugInfoProvider: null);

        if (langVersion >= settings.GetMinimumRequiredVersion())
            decompiler.LanguageVersion = langVersion;

        using (var writer = new StreamWriter(File.Create(csprojPath), FileOps.Utf8NoBom))
        {
            decompiler.DecompileProject(module, asmOutDir, writer);
        }

        return decompiler.Errors.Count;
    }

    private static void NormalizeProjectFile(
        string csprojPath,
        string actualProjectDir,
        string langVersion,
        string? targetFramework,
        bool forceLibrary,
        string? finalHintBaseDir)
    {
        var doc = XDocument.Load(csprojPath, LoadOptions.None);
        var root = doc.Root ?? throw new InvalidDataException($"Project XML has no root element: '{csprojPath}'.");
        var ns = root.Name.Namespace;

        if (forceLibrary)
            CsprojRetargeter.SetOrAddProperty(root, ns, "OutputType", "Library");
        if (!string.IsNullOrWhiteSpace(targetFramework))
            CsprojRetargeter.SetOrAddProperty(root, ns, "TargetFramework", targetFramework.Trim());

        CsprojRetargeter.SetOrAddProperty(root, ns, "LangVersion", langVersion);

        if (finalHintBaseDir is not null)
        {
            foreach (var hintEl in root.Descendants()
                         .Where(e => string.Equals(e.Name.LocalName, "HintPath", StringComparison.OrdinalIgnoreCase)))
            {
                var raw = hintEl.Value.Trim();
                if (string.IsNullOrEmpty(raw))
                    continue;
                var normalizedRaw = raw.Replace('\\', Path.DirectorySeparatorChar);
                var targetFile = Path.IsPathRooted(normalizedRaw)
                    ? Path.GetFullPath(normalizedRaw)
                    : Path.GetFullPath(Path.Combine(actualProjectDir, normalizedRaw));
                hintEl.Value = PathSafety.GetRelativeUnixPath(finalHintBaseDir, targetFile);
            }
        }

        CsprojRetargeter.SaveXmlAtomic(csprojPath, doc);
    }
}
