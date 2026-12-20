using Sfm.Common.Services.Config;
using Sfm.Tools.Services.Il2Cpp;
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
        var projectPath = ResolveProjectPath(repoRoot, config, assembly, projectPathOverride);
        var loaded = _projectLoader.Load(projectPath);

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

    private string ResolveProjectPath(
        string repoRoot,
        ResolvedConfig config,
        string assembly,
        string? projectPathOverride)
    {
        if (!string.IsNullOrWhiteSpace(projectPathOverride))
            return Path.GetFullPath(projectPathOverride);

        var decompiledRoot = _configResolver.ResolveDecompiledRoot(config, repoRoot);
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
