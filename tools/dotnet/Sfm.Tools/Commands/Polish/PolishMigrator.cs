using JetBrains.Annotations;
using Microsoft.CodeAnalysis;
using Microsoft.Extensions.Logging;
using Sfm.Common.Services;
using Sfm.Common.Services.Config;
using Sfm.Common.Services.Serialization;
using Sfm.Tools.Services.Polish;
using Sfm.Tools.Services.Polish.Analysis;
using Sfm.Tools.Services.Polish.Planning;
using Sfm.Tools.Services.Polish.Verification;
using Sfm.Tools.Services.Roslyn;

namespace Sfm.Tools.Commands.Polish;

[UsedImplicitly(ImplicitUseTargetFlags.WithMembers)]
internal sealed record PolishPlanMigrationEntry(
    string RelativePath,
    string Status,
    string? Reason = null);

[UsedImplicitly(ImplicitUseTargetFlags.WithMembers)]
internal sealed record PolishAssemblyMigrationReport(
    string Assembly,
    int TotalPlans,
    int KeptValid,
    int DeletedUpstream,
    int StashedStale,
    List<PolishPlanMigrationEntry> Entries);

[UsedImplicitly(ImplicitUseTargetFlags.WithMembers)]
internal sealed record PolishMigrateSummary(
    string ReconstructedRoot,
    string DatasetDir,
    bool DryRun,
    List<PolishAssemblyMigrationReport> Assemblies);

internal sealed class PolishMigrator(
    RepoConfigService configService,
    SerializationService serializer,
    ProjectLoader projectLoader,
    CompilationReferenceIndexBuilder indexBuilder,
    PolishPlanApplier planApplier,
    IlEquivalenceVerifier ilVerifier,
    ILogger<PolishMigrator> logger)
{
    private readonly RepoConfigService _configService = configService;
    private readonly SerializationService _serializer = serializer;
    private readonly ProjectLoader _projectLoader = projectLoader;
    private readonly CompilationReferenceIndexBuilder _indexBuilder = indexBuilder;
    private readonly PolishPlanApplier _planApplier = planApplier;
    private readonly IlEquivalenceVerifier _ilVerifier = ilVerifier;
    private readonly ILogger<PolishMigrator> _logger = logger;

    public PolishMigrateSummary Migrate(
        string repoRoot,
        string? datasetDir,
        string? reconstructedRoot,
        string assembly,
        bool allAssemblies,
        bool renameObfuscatedPrivateMembers,
        bool dryRun)
    {
        var resolvedDataset = !string.IsNullOrWhiteSpace(datasetDir)
            ? Path.GetFullPath(datasetDir)
            : Path.Combine(repoRoot, "extracted", "polished-cs");
        var resolvedReconstructed = ResolveReconstructedRoot(repoRoot, reconstructedRoot);
        if (!Directory.Exists(resolvedReconstructed))
        {
            throw new DirectoryNotFoundException(
                $"Reconstructed root not found: '{resolvedReconstructed}'. Run ./extracted/reconstructed-cs/extract.sh first.");
        }

        var plansRoot = Path.Combine(resolvedDataset, "plans");
        var targetAssemblies = ResolveTargetAssemblies(plansRoot, assembly, allAssemblies);
        var reports = new List<PolishAssemblyMigrationReport>(targetAssemblies.Count);

        foreach (var asm in targetAssemblies)
        {
            reports.Add(MigrateAssembly(
                asm,
                resolvedReconstructed,
                resolvedDataset,
                renameObfuscatedPrivateMembers,
                dryRun));
        }

        return new PolishMigrateSummary(
            ReconstructedRoot: resolvedReconstructed,
            DatasetDir: resolvedDataset,
            DryRun: dryRun,
            Assemblies: reports);
    }

    private string ResolveReconstructedRoot(string repoRoot, string? reconstructedRoot)
    {
        if (!string.IsNullOrWhiteSpace(reconstructedRoot))
            return Path.GetFullPath(reconstructedRoot);

        var config = _configService.Load(repoRoot);
        if (!config.TryBind<string>("datasets.reconstructedRoot", out var rel) || string.IsNullOrWhiteSpace(rel))
            return Path.Combine(repoRoot, "extracted", "reconstructed-cs", "output");

        return Path.IsPathRooted(rel) ? Path.GetFullPath(rel) : Path.GetFullPath(Path.Combine(repoRoot, rel));
    }

    private static List<string> ResolveTargetAssemblies(string plansRoot, string assembly, bool allAssemblies)
    {
        if (!allAssemblies)
            return [assembly.Trim()];

        if (!Directory.Exists(plansRoot))
            return [];

        return Directory.EnumerateDirectories(plansRoot)
            .Select(Path.GetFileName)
            .Where(static n => !string.IsNullOrWhiteSpace(n))
            .Select(static n => n!)
            .OrderBy(static n => n, StringComparer.Ordinal)
            .ToList();
    }

    private PolishAssemblyMigrationReport MigrateAssembly(
        string assembly,
        string reconstructedRoot,
        string datasetDir,
        bool renameObfuscatedPrivateMembers,
        bool dryRun)
    {
        var plansDir = Path.Combine(datasetDir, "plans", assembly);
        if (!Directory.Exists(plansDir))
            return new PolishAssemblyMigrationReport(assembly, 0, 0, 0, 0, []);

        var planFiles = Directory.EnumerateFiles(plansDir, "*.json", SearchOption.AllDirectories)
            .Select(Path.GetFullPath)
            .Select(full => (RelPath: PathSafety.GetRelativeUnixPath(plansDir, full), FullPath: full))
            .OrderBy(static item => item.RelPath, StringComparer.Ordinal)
            .ToList();

        if (planFiles.Count == 0)
            return new PolishAssemblyMigrationReport(assembly, 0, 0, 0, 0, []);

        var csprojPath = Path.Combine(reconstructedRoot, assembly, $"{assembly}.csproj");
        var entries = new Dictionary<string, PolishPlanMigrationEntry>(StringComparer.Ordinal);

        if (!File.Exists(csprojPath))
        {
            foreach (var (relPath, _) in planFiles)
                entries[relPath] = new PolishPlanMigrationEntry(relPath, "deletedUpstream", "Assembly removed in new baseline");
        }
        else
        {
            var project = _projectLoader.Load(csprojPath);
            var referenceIndex = _indexBuilder.Build(
                project.Compilation,
                includeNamedArguments: true,
                includeStringLiterals: renameObfuscatedPrivateMembers);

            var validCandidates = new List<AppliedCandidate>();

            foreach (var (relPlanPath, fullPlanPath) in planFiles)
            {
                if (!relPlanPath.EndsWith(".cs.json", StringComparison.Ordinal))
                {
                    entries[relPlanPath] = new PolishPlanMigrationEntry(relPlanPath, "stashedStale", "Plan file must end with '.cs.json'");
                    continue;
                }

                var relCsPath = relPlanPath[..^".json".Length];
                var targetPath = Path.GetFullPath(Path.Combine(project.ProjectDir, relCsPath));
                if (!project.TreesByFullPath.TryGetValue(targetPath, out var origTree))
                {
                    entries[relPlanPath] = new PolishPlanMigrationEntry(relPlanPath, "deletedUpstream", "Target C# file removed in new baseline");
                    continue;
                }

                PolishPlan plan;
                try
                {
                    plan = _serializer.DeserializeJson<PolishPlan?>(File.ReadAllText(fullPlanPath))
                           ?? throw new InvalidDataException("Plan deserialized to null.");
                }
                catch (Exception ex)
                {
                    entries[relPlanPath] = new PolishPlanMigrationEntry(relPlanPath, "stashedStale", $"Invalid plan JSON: {ex.Message}");
                    continue;
                }

                var applied = _planApplier.Apply(
                    project,
                    targetPath,
                    plan,
                    referenceIndex,
                    renameObfuscatedPrivateMembers);

                if (!applied.Success)
                {
                    var reason = applied.ValidationErrors.FirstOrDefault() ?? "Plan validation failed";
                    entries[relPlanPath] = new PolishPlanMigrationEntry(relPlanPath, "stashedStale", reason);
                    continue;
                }

                if (applied.AppliedRenames.Count == 0 && applied.AppliedComments == 0)
                {
                    entries[relPlanPath] = new PolishPlanMigrationEntry(relPlanPath, "keptValid");
                    continue;
                }

                validCandidates.Add(new AppliedCandidate(relPlanPath, origTree, applied));
            }

            VerifyCandidatesIl(project, validCandidates, entries);
        }

        var ordered = entries.Values.OrderBy(static e => e.RelativePath, StringComparer.Ordinal).ToList();
        if (!dryRun)
            ApplyMigrationMoves(datasetDir, assembly, plansDir, ordered);

        var kept = ordered.Count(static e => e.Status == "keptValid");
        var deleted = ordered.Count(static e => e.Status == "deletedUpstream");
        var stashed = ordered.Count(static e => e.Status == "stashedStale");

        _logger.LogInformation(
            "Migrated polish plans for {Assembly}: total={Total}, kept={Kept}, deleted={Deleted}, stashed={Stashed}",
            assembly, ordered.Count, kept, deleted, stashed);

        return new PolishAssemblyMigrationReport(assembly, ordered.Count, kept, deleted, stashed, ordered);
    }

    private void VerifyCandidatesIl(
        LoadedProject project,
        List<AppliedCandidate> candidates,
        Dictionary<string, PolishPlanMigrationEntry> entries)
    {
        if (candidates.Count == 0)
            return;

        if (VerifyGroup(project, candidates).Passed)
        {
            foreach (var c in candidates)
                entries[c.RelPlanPath] = new PolishPlanMigrationEntry(c.RelPlanPath, "keptValid");
            return;
        }

        foreach (var c in candidates)
        {
            var single = VerifyGroup(project, [c]);
            if (single.Passed)
            {
                entries[c.RelPlanPath] = new PolishPlanMigrationEntry(c.RelPlanPath, "keptValid");
            }
            else
            {
                var err = single.CompileErrors.FirstOrDefault()
                          ?? (single.Diffs.Count > 0
                              ? $"IL diff in {single.Diffs[0].TypeName}.{single.Diffs[0].MemberName} ({single.Diffs[0].Category})"
                              : "IL equivalence verification failed");
                entries[c.RelPlanPath] = new PolishPlanMigrationEntry(c.RelPlanPath, "stashedStale", err);
            }
        }
    }

    private IlVerificationResult VerifyGroup(LoadedProject project, IReadOnlyList<AppliedCandidate> group)
    {
        var edits = new List<(SyntaxTree, string)>(group.Count);
        var authParams = new List<AuthorizedParameterRename>();
        var authLifted = new List<AuthorizedLiftedLocalRename>();
        var authPrivate = new List<AuthorizedPrivateMemberRename>();
        var targetTypes = new HashSet<string>(StringComparer.Ordinal);

        foreach (var item in group)
        {
            edits.Add((item.OriginalTree, item.Applied.ModifiedSource!));
            authParams.AddRange(item.Applied.AuthorizedParameterRenames);
            authLifted.AddRange(item.Applied.AuthorizedLiftedLocalRenames);
            authPrivate.AddRange(item.Applied.AuthorizedPrivateMemberRenames);
            targetTypes.UnionWith(item.Applied.TargetTypeFullNames);
        }

        return _ilVerifier.Verify(
            project.Compilation,
            edits,
            project.ParseOptions,
            authParams,
            authLifted,
            targetTypes,
            authPrivate);
    }

    private static void ApplyMigrationMoves(
        string datasetDir,
        string assembly,
        string plansDir,
        IReadOnlyList<PolishPlanMigrationEntry> entries)
    {
        var staleDir = Path.Combine(datasetDir, "stale", assembly);
        foreach (var entry in entries)
        {
            if (entry.Status is not ("deletedUpstream" or "stashedStale"))
                continue;

            var relOs = entry.RelativePath.Replace('/', Path.DirectorySeparatorChar);
            var srcPath = Path.Combine(plansDir, relOs);
            var dstPath = Path.Combine(staleDir, relOs);
            Directory.CreateDirectory(Path.GetDirectoryName(dstPath)!);
            File.Move(srcPath, dstPath, overwrite: true);
        }

        var plansRoot = Path.Combine(datasetDir, "plans");
        if (Directory.Exists(plansRoot))
            FileOps.PruneEmptyDirectories(plansRoot);
    }

    private sealed record AppliedCandidate(
        string RelPlanPath,
        SyntaxTree OriginalTree,
        PlanApplicationOutput Applied);
}
