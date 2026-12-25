using System.Xml.Linq;
using Sfm.Common.Services.Config;
using Sfm.Tools.Services.Il2Cpp;
using Sfm.Tools.Services.Reconstruction;
using Sfm.Tools.Services.Reconstruction.Triage;
using Sfm.Tools.Services.Roslyn;

namespace Sfm.Tools.Commands.Reconstruction;

internal sealed class ReconstructionTriageService(
    ReconstructConfigResolver configResolver,
    ProjectLoader projectLoader,
    ReconstructionTriageAnalyzer analyzer)
{
    private readonly ReconstructConfigResolver _configResolver = configResolver;
    private readonly ProjectLoader _projectLoader = projectLoader;
    private readonly ReconstructionTriageAnalyzer _analyzer = analyzer;

    public TriageReport Triage(
        string repoRoot,
        string assembly = "Assembly-CSharp",
        string? projectPathOverride = null,
        string? recoveryReportOverride = null,
        bool includeClean = false,
        bool includeNonReconstructable = false,
        int? top = null)
    {
        var config = _configResolver.LoadConfig(repoRoot);
        var backend = _configResolver.ResolveScriptingBackend(config);
        var projectPath = ResolveProjectPath(config, assembly, projectPathOverride);
        var refDirs = ResolveReferenceDirs(config, backend, projectPath, !string.IsNullOrWhiteSpace(projectPathOverride));
        var additionalReferenceDlls = EnumerateAdditionalReferenceDlls(refDirs, assembly);
        var loaded = _projectLoader.Load(projectPath, additionalReferenceDlls: additionalReferenceDlls);

        var recoveryByMetadataType = LoadRecoveryReport(config, assembly, recoveryReportOverride);

        return _analyzer.Analyze(new TriageAnalysisOptions(
            Assembly: assembly,
            Backend: backend,
            LoadedProject: loaded,
            RecoveryByMetadataType: recoveryByMetadataType,
            IncludeClean: includeClean,
            IncludeNonReconstructable: includeNonReconstructable,
            Top: top));
    }

    private static IReadOnlyList<string> ResolveReferenceDirs(
        ResolvedConfig config,
        string backend,
        string projectPath,
        bool hasExplicitProject)
    {
        var hintDirs = TryResolveHintParentDirs(projectPath);
        var configuredDir = TryResolveConfiguredReferenceDir(config, backend);

        if (hasExplicitProject)
            return hintDirs.Count > 0 ? hintDirs : configuredDir is not null ? [configuredDir] : [];

        return configuredDir is not null ? [configuredDir] : hintDirs;
    }

    private static IReadOnlyList<string>? EnumerateAdditionalReferenceDlls(
        IReadOnlyList<string> refDirs,
        string assembly)
    {
        if (refDirs.Count == 0)
            return null;

        if (refDirs.Count == 1)
            return CsprojRetargeter.EnumerateReferenceDlls(refDirs[0], assembly);

        var merged = new List<string>();
        var seenNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var dir in refDirs)
        {
            foreach (var dll in CsprojRetargeter.EnumerateReferenceDlls(dir, assembly))
            {
                if (seenNames.Add(Path.GetFileNameWithoutExtension(dll)))
                    merged.Add(dll);
            }
        }

        return merged;
    }

    private static string? TryResolveConfiguredReferenceDir(ResolvedConfig config, string backend)
    {
        var key = backend == "mono" ? "datasets.managedDir" : "datasets.cpp2ilOutput";
        if (!config.TryBind<string>(key, out var raw) || string.IsNullOrWhiteSpace(raw))
            return null;

        var full = config.ResolvePath(raw);
        return Directory.Exists(full) ? full : null;
    }

    private static List<string> TryResolveHintParentDirs(string projectPath)
    {
        var dirs = new List<string>();
        if (!File.Exists(projectPath))
            return dirs;

        var projectDir = Path.GetDirectoryName(projectPath);
        if (string.IsNullOrEmpty(projectDir))
            return dirs;

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var doc = XDocument.Load(projectPath);
        foreach (var hintEl in doc.Descendants().Where(e =>
                     string.Equals(e.Name.LocalName, "HintPath", StringComparison.OrdinalIgnoreCase)))
        {
            var rawHint = hintEl.Value.Trim().Replace('\\', Path.DirectorySeparatorChar);
            if (string.IsNullOrEmpty(rawHint))
                continue;

            var full = Path.GetFullPath(Path.Combine(projectDir, rawHint));
            if (File.Exists(full))
            {
                var dir = Path.GetDirectoryName(full);
                if (!string.IsNullOrEmpty(dir) && Directory.Exists(dir) && seen.Add(dir))
                    dirs.Add(dir);
            }
        }

        return dirs;
    }

    private string ResolveProjectPath(
        ResolvedConfig config,
        string assembly,
        string? projectPathOverride)
    {
        if (!string.IsNullOrWhiteSpace(projectPathOverride))
            return Path.GetFullPath(projectPathOverride);

        var decompiledRoot = _configResolver.ResolveDecompiledRoot(config);
        var projectPath = Path.GetFullPath(Path.Combine(decompiledRoot, assembly, $"{assembly}.csproj"));
        if (!File.Exists(projectPath))
        {
            throw new FileNotFoundException(
                $"Decompiled project not found at '{projectPath}'. Run extracted/decompiled-cs/extract.sh or pass --project.",
                projectPath);
        }

        return projectPath;
    }

    private static IReadOnlyDictionary<string, Cpp2IlRecoveryTypeInfo>? LoadRecoveryReport(
        ResolvedConfig config,
        string assembly,
        string? explicitPath)
    {
        string? reportPath;
        if (!string.IsNullOrWhiteSpace(explicitPath))
        {
            reportPath = Path.GetFullPath(explicitPath);
            if (!File.Exists(reportPath))
                throw new FileNotFoundException($"Recovery report not found: {reportPath}", reportPath);
        }
        else if (config.TryBind<string>("datasets.cpp2ilOutput", out var configuredCpp2Il) &&
                 !string.IsNullOrWhiteSpace(configuredCpp2Il))
        {
            reportPath = Path.Combine(config.ResolvePath(configuredCpp2Il), "recovery-report.json");
            if (!File.Exists(reportPath))
                return null;
        }
        else
        {
            return null;
        }

        return Cpp2IlRecoveryReportReader.ReadByMetadataType(reportPath, assembly);
    }
}
