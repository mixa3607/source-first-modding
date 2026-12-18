using Sfm.Common.Services.Config;
using Sfm.Tools.Services.Il2Cpp;
using Sfm.Tools.Services.Reconstruction.Triage;
using Sfm.Tools.Services.Roslyn;

namespace Sfm.Tools.Commands.Reconstruction;

internal sealed class ReconstructionTriageService(
    ReconstructConfigResolver configResolver,
    IProjectLoader projectLoader,
    IReconstructionTriageAnalyzer analyzer)
{
    private readonly ReconstructConfigResolver _configResolver = configResolver;
    private readonly IProjectLoader _projectLoader = projectLoader;
    private readonly IReconstructionTriageAnalyzer _analyzer = analyzer;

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
        var projectPath = ResolveProjectPath(repoRoot, config, backend, assembly, projectPathOverride);
        var loaded = _projectLoader.Load(projectPath);

        var recoveryByMetadataType = LoadRecoveryReport(repoRoot, config, backend, assembly, recoveryReportOverride);

        using var il2CppIndex = TryOpenIl2CppIndex(repoRoot, config, backend);
        return _analyzer.Analyze(new TriageAnalysisOptions(
            Assembly: assembly,
            Backend: backend,
            LoadedProject: loaded,
            RecoveryByMetadataType: recoveryByMetadataType,
            Il2CppIndex: il2CppIndex,
            IncludeClean: includeClean,
            IncludeNonReconstructable: includeNonReconstructable,
            Top: top));
    }

    private string ResolveProjectPath(
        string repoRoot,
        ResolvedConfig config,
        string backend,
        string assembly,
        string? projectPathOverride)
    {
        if (!string.IsNullOrWhiteSpace(projectPathOverride))
            return Path.GetFullPath(projectPathOverride);

        var decompiledRoot = _configResolver.ResolveDecompiledRoot(config, repoRoot, backend);
        var projectPath = Path.GetFullPath(Path.Combine(decompiledRoot, assembly, $"{assembly}.csproj"));
        if (!File.Exists(projectPath))
        {
            throw new FileNotFoundException(
                $"Decompiled project not found at '{projectPath}'. Run extracted/decompiled-cs/extract.sh or pass --project.",
                projectPath);
        }

        return projectPath;
    }

    private IReadOnlyDictionary<string, Cpp2IlRecoveryTypeInfo>? LoadRecoveryReport(
        string repoRoot,
        ResolvedConfig config,
        string backend,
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
        else if (backend == "il2cpp")
        {
            var cpp2IlDir = _configResolver.ResolveCpp2IlOutputDir(config, repoRoot);
            reportPath = Path.Combine(cpp2IlDir, "recovery-report.json");
            if (!File.Exists(reportPath))
                return null;
        }
        else
        {
            return null;
        }

        return Cpp2IlRecoveryReportReader.ReadByMetadataType(reportPath, assembly);
    }

    private Il2CppIndex? TryOpenIl2CppIndex(string repoRoot, ResolvedConfig config, string backend)
    {
        if (backend != "il2cpp")
            return null;

        var sqlitePath = _configResolver.ResolveIl2CppDatabasePath(config, repoRoot);
        return File.Exists(sqlitePath) ? new Il2CppIndex(sqlitePath) : null;
    }
}
