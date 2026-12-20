using System.Text;
using JetBrains.Annotations;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.Extensions.Logging;
using Sfm.Common.Services;
using Sfm.Tools.Services.Reconstruction;
using Sfm.Tools.Services.Roslyn;

namespace Sfm.Tools.Commands.Reconstruction;

[UsedImplicitly(ImplicitUseTargetFlags.WithMembers)]
internal sealed record OverrideMigrationEntry(
    string RelativePath,
    string Status,
    string? Reason = null);

[UsedImplicitly(ImplicitUseTargetFlags.WithMembers)]
internal sealed record AssemblyMigrationReport(
    string Assembly,
    int TotalOverrides,
    int KeptUnchanged,
    int Merged3Way,
    int DeletedUpstream,
    int StashedStale,
    List<OverrideMigrationEntry> Entries);

[UsedImplicitly(ImplicitUseTargetFlags.WithMembers)]
internal sealed record ReconstructionMigrateSummary(
    string Backend,
    string PrevDecompiledRoot,
    string NextDecompiledRoot,
    string DatasetDir,
    bool DryRun,
    List<AssemblyMigrationReport> Assemblies);

internal sealed class ReconstructionMigrator(
    ReconstructConfigResolver configResolver,
    ProjectLoader projectLoader,
    ILogger<ReconstructionMigrator> logger)
{
    private static readonly HashSet<string> CsExtensions = new(StringComparer.OrdinalIgnoreCase) { ".cs" };

    private readonly ReconstructConfigResolver _configResolver = configResolver;
    private readonly ProjectLoader _projectLoader = projectLoader;
    private readonly ILogger<ReconstructionMigrator> _logger = logger;

    public async Task<ReconstructionMigrateSummary> MigrateAsync(
        string repoRoot,
        string? datasetDir,
        string? prevVersion,
        string? prevDir,
        string assembly,
        bool allAssemblies,
        bool dryRun,
        CancellationToken cancellationToken)
    {
        var config = _configResolver.LoadConfig(repoRoot);
        var backend = _configResolver.ResolveScriptingBackend(config);
        var nextDecompiledRoot = _configResolver.ResolveDecompiledRoot(config, repoRoot, backend);
        if (!Directory.Exists(nextDecompiledRoot))
        {
            throw new DirectoryNotFoundException(
                $"New decompiled root not found: '{nextDecompiledRoot}'. Run ./extracted/decompiled-cs/extract.sh first.");
        }

        var prevDecompiledRoot = _configResolver.ResolvePrevDecompiledRoot(repoRoot, backend, prevVersion, prevDir);
        if (!Directory.Exists(prevDecompiledRoot))
        {
            throw new DirectoryNotFoundException(
                $"Previous decompiled root not found: '{prevDecompiledRoot}'. Check --prev <ver> or --prev-dir <dir>.");
        }

        var resolvedDataset = !string.IsNullOrWhiteSpace(datasetDir)
            ? Path.GetFullPath(datasetDir)
            : Path.Combine(repoRoot, "extracted", "reconstructed-cs");
        var refDir = _configResolver.ResolveReferenceDir(config, repoRoot, backend);

        var overridesRoot = Path.Combine(resolvedDataset, "overrides");
        var targetAssemblies = ResolveTargetAssemblies(config, overridesRoot, assembly, allAssemblies);

        var reports = new List<AssemblyMigrationReport>(targetAssemblies.Count);
        foreach (var asm in targetAssemblies)
        {
            reports.Add(await MigrateAssemblyAsync(
                asm,
                backend,
                prevDecompiledRoot,
                nextDecompiledRoot,
                resolvedDataset,
                refDir,
                dryRun,
                cancellationToken));
        }

        return new ReconstructionMigrateSummary(
            Backend: backend,
            PrevDecompiledRoot: prevDecompiledRoot,
            NextDecompiledRoot: nextDecompiledRoot,
            DatasetDir: resolvedDataset,
            DryRun: dryRun,
            Assemblies: reports);
    }

    private List<string> ResolveTargetAssemblies(
        Sfm.Common.Services.Config.ResolvedConfig config,
        string overridesRoot,
        string assembly,
        bool allAssemblies)
    {
        if (!allAssemblies)
            return [assembly.Trim()];

        var set = new HashSet<string>(_configResolver.LoadConfiguredUserAssemblies(config), StringComparer.Ordinal);
        if (Directory.Exists(overridesRoot))
        {
            foreach (var dir in Directory.EnumerateDirectories(overridesRoot))
                set.Add(Path.GetFileName(dir));
        }

        return set.OrderBy(static n => n, StringComparer.Ordinal).ToList();
    }

    private async Task<AssemblyMigrationReport> MigrateAssemblyAsync(
        string assembly,
        string backend,
        string prevDecompiledRoot,
        string nextDecompiledRoot,
        string datasetDir,
        string refDir,
        bool dryRun,
        CancellationToken cancellationToken)
    {
        var overridesDir = Path.Combine(datasetDir, "overrides", assembly);
        if (!Directory.Exists(overridesDir))
            return new AssemblyMigrationReport(assembly, 0, 0, 0, 0, 0, []);

        var overrideFiles = FileOps.EnumerateFilesDeterministic(overridesDir, CsExtensions)
            .Select(full => (RelPath: PathSafety.GetRelativeUnixPath(overridesDir, full), FullPath: full))
            .Where(item => !string.Equals(item.RelPath, ReconstructionAttributeStamper.AttributeFileName, StringComparison.Ordinal))
            .ToList();

        if (overrideFiles.Count == 0)
            return new AssemblyMigrationReport(assembly, 0, 0, 0, 0, 0, []);

        var prevAsmDir = Path.Combine(prevDecompiledRoot, assembly);
        var nextAsmDir = Path.Combine(nextDecompiledRoot, assembly);
        var assemblyRemovedUpstream = !Directory.Exists(nextAsmDir);

        var entries = new Dictionary<string, OverrideMigrationEntry>(StringComparer.Ordinal);
        var candidateSources = new Dictionary<string, (string Source, bool IsMerged)>(StringComparer.Ordinal);

        if (assemblyRemovedUpstream)
        {
            foreach (var (relPath, _) in overrideFiles)
                entries[relPath] = new OverrideMigrationEntry(relPath, "deletedUpstream", "Assembly removed in new baseline");
        }
        else
        {
            foreach (var (relPath, fullOverridePath) in overrideFiles)
            {
                var relOsPath = relPath.Replace('/', Path.DirectorySeparatorChar);
                var prevPath = Path.Combine(prevAsmDir, relOsPath);
                var nextPath = Path.Combine(nextAsmDir, relOsPath);

                if (!File.Exists(nextPath))
                {
                    entries[relPath] = new OverrideMigrationEntry(relPath, "deletedUpstream", "File removed in new baseline");
                    continue;
                }

                if (!File.Exists(prevPath))
                {
                    entries[relPath] = new OverrideMigrationEntry(relPath, "stashedStale", $"Previous decompiled baseline missing at '{prevPath}'");
                    continue;
                }

                var overrideText = await File.ReadAllTextAsync(fullOverridePath, Encoding.UTF8, cancellationToken);
                var prevText = await File.ReadAllTextAsync(prevPath, Encoding.UTF8, cancellationToken);
                var nextText = await File.ReadAllTextAsync(nextPath, Encoding.UTF8, cancellationToken);

                var normalizedNext = NormalizeDecompiled(nextText);
                var unchangedUpstream = string.Equals(NormalizeDecompiled(prevText), normalizedNext, StringComparison.Ordinal) &&
                                        !(backend == "il2cpp" && ContainsOpaqueDecompilerStub(nextText));

                if (unchangedUpstream || string.Equals(NormalizeDecompiled(overrideText), normalizedNext, StringComparison.Ordinal))
                {
                    candidateSources[relPath] = (overrideText, IsMerged: false);
                    continue;
                }

                if (backend == "mono")
                {
                    var (clean, mergedText) = await GitMergeFile.MergeTextAsync(
                        fullOverridePath, prevPath, nextPath, "override", "prev", "next", cancellationToken);
                    if (clean)
                    {
                        candidateSources[relPath] = (mergedText, IsMerged: true);
                        continue;
                    }

                    entries[relPath] = new OverrideMigrationEntry(relPath, "stashedStale", "3-way merge conflict between override and upstream changes");
                    continue;
                }

                entries[relPath] = new OverrideMigrationEntry(relPath, "stashedStale", "Upstream decompiled body changed; requires delta reconstruction");
            }
        }

        if (candidateSources.Count > 0)
        {
            var compileErrorsByRelPath = VerifyCandidatesCompile(assembly, nextAsmDir, overridesDir, refDir, candidateSources);
            foreach (var (relPath, (_, isMerged)) in candidateSources)
            {
                entries[relPath] = compileErrorsByRelPath.TryGetValue(relPath, out var errMsg)
                    ? new OverrideMigrationEntry(relPath, "stashedStale", $"Compile error against new assemblies: {errMsg}")
                    : new OverrideMigrationEntry(relPath, isMerged ? "merged3Way" : "keptUnchanged");
            }
        }

        var orderedEntries = entries.Values.OrderBy(static e => e.RelativePath, StringComparer.Ordinal).ToList();
        if (!dryRun)
            ApplyMigrationChanges(datasetDir, assembly, overridesDir, orderedEntries, candidateSources, assemblyRemovedUpstream);

        var kept = orderedEntries.Count(static e => e.Status == "keptUnchanged");
        var merged = orderedEntries.Count(static e => e.Status == "merged3Way");
        var deleted = orderedEntries.Count(static e => e.Status == "deletedUpstream");
        var stashed = orderedEntries.Count(static e => e.Status == "stashedStale");

        _logger.LogInformation(
            "Migrated overrides for {Assembly}: total={Total}, kept={Kept}, merged3Way={Merged}, deleted={Deleted}, stashed={Stashed}",
            assembly, orderedEntries.Count, kept, merged, deleted, stashed);

        return new AssemblyMigrationReport(assembly, orderedEntries.Count, kept, merged, deleted, stashed, orderedEntries);
    }

    private Dictionary<string, string> VerifyCandidatesCompile(
        string assembly,
        string nextAsmDir,
        string overridesDir,
        string refDir,
        IReadOnlyDictionary<string, (string Source, bool IsMerged)> candidateSources)
    {
        var csprojPath = Path.Combine(nextAsmDir, $"{assembly}.csproj");
        var propsPrefix = PathSafety.NormalizeDirectoryPath(Path.Combine(nextAsmDir, "Properties")) + Path.DirectorySeparatorChar;
        var refDlls = CsprojRetargeter.EnumerateReferenceDlls(Path.GetFullPath(refDir), assembly);
        var baseline = _projectLoader.Load(
            csprojPath,
            overrideReferenceDlls: refDlls,
            includeTree: (path, tree) =>
                !path.StartsWith(propsPrefix, StringComparison.Ordinal) &&
                !CsprojRetargeter.IsGeneratedBoilerplateTree(tree));

        var baseCompilation = baseline.Compilation;
        var attrSrc = Path.Combine(overridesDir, ReconstructionAttributeStamper.AttributeFileName);
        if (File.Exists(attrSrc))
        {
            var attrTree = CSharpSyntaxTree.ParseText(
                File.ReadAllText(attrSrc, Encoding.UTF8),
                baseline.ParseOptions,
                path: attrSrc,
                encoding: FileOps.Utf8NoBom);
            baseCompilation = baseCompilation.AddSyntaxTrees(attrTree);
        }

        var baselineErrorKeys = CollectErrorKeys(baseCompilation);
        var origTrees = new Dictionary<string, SyntaxTree>(StringComparer.Ordinal);
        var candTrees = new Dictionary<string, SyntaxTree>(StringComparer.Ordinal);
        var combined = baseCompilation;

        foreach (var (relPath, (source, _)) in candidateSources)
        {
            var fullPath = Path.GetFullPath(Path.Combine(nextAsmDir, relPath.Replace('/', Path.DirectorySeparatorChar)));
            if (!baseline.TreesByFullPath.TryGetValue(fullPath, out var origTree))
                continue;

            var candTree = CSharpSyntaxTree.ParseText(source, baseline.ParseOptions, path: fullPath, encoding: origTree.Encoding);
            origTrees[relPath] = origTree;
            candTrees[relPath] = candTree;
            combined = combined.ReplaceSyntaxTree(origTree, candTree);
        }

        var errorsByRel = new Dictionary<string, string>(StringComparer.Ordinal);
        if (!HasNewErrors(combined, baselineErrorKeys))
            return errorsByRel;

        var surviving = baseCompilation;
        foreach (var (relPath, candTree) in candTrees)
        {
            var single = baseCompilation.ReplaceSyntaxTree(origTrees[relPath], candTree);
            if (TryFindFirstNewError(single, baselineErrorKeys, out var err))
            {
                errorsByRel[relPath] = err;
            }
            else
            {
                surviving = surviving.ReplaceSyntaxTree(origTrees[relPath], candTree);
            }
        }

        if (HasNewErrors(surviving, baselineErrorKeys))
        {
            foreach (var diag in EnumerateNewErrors(surviving, baselineErrorKeys))
            {
                if (diag.Location.SourceTree is { } tree &&
                    PathSafety.TryGetRelativeUnixPath(nextAsmDir, tree.FilePath, out var rel) &&
                    candTrees.ContainsKey(rel))
                {
                    errorsByRel.TryAdd(rel, $"{diag.Id}: {diag.GetMessage()}");
                }
            }
        }

        return errorsByRel;
    }

    private static HashSet<string> CollectErrorKeys(CSharpCompilation compilation) =>
        compilation.GetDiagnostics()
            .Where(static d => d.Severity == DiagnosticSeverity.Error)
            .Select(FormatErrorKey)
            .ToHashSet(StringComparer.Ordinal);

    private static IEnumerable<Diagnostic> EnumerateNewErrors(CSharpCompilation compilation, HashSet<string> baselineErrors) =>
        compilation.GetDiagnostics()
            .Where(d => d.Severity == DiagnosticSeverity.Error && !baselineErrors.Contains(FormatErrorKey(d)));

    private static bool HasNewErrors(CSharpCompilation compilation, HashSet<string> baselineErrors) =>
        EnumerateNewErrors(compilation, baselineErrors).Any();

    private static bool TryFindFirstNewError(CSharpCompilation compilation, HashSet<string> baselineErrors, out string message)
    {
        var first = EnumerateNewErrors(compilation, baselineErrors).FirstOrDefault();
        if (first is null)
        {
            message = string.Empty;
            return false;
        }

        message = $"{first.Id}: {first.GetMessage()}";
        return true;
    }

    private static string FormatErrorKey(Diagnostic d) =>
        $"{d.Location.SourceTree?.FilePath}:{d.Id}:{d.GetMessage()}";

    private static void ApplyMigrationChanges(
        string datasetDir,
        string assembly,
        string overridesDir,
        IReadOnlyList<OverrideMigrationEntry> entries,
        IReadOnlyDictionary<string, (string Source, bool IsMerged)> candidateSources,
        bool assemblyRemovedUpstream)
    {
        var staleDir = Path.Combine(datasetDir, "stale", assembly);
        foreach (var entry in entries)
        {
            var relOs = entry.RelativePath.Replace('/', Path.DirectorySeparatorChar);
            var srcOverridePath = Path.Combine(overridesDir, relOs);

            if (entry.Status == "merged3Way")
            {
                FileOps.WriteAllTextUtf8(srcOverridePath, candidateSources[entry.RelativePath].Source);
            }
            else if (entry.Status is "deletedUpstream" or "stashedStale")
            {
                var destStalePath = Path.Combine(staleDir, relOs);
                Directory.CreateDirectory(Path.GetDirectoryName(destStalePath)!);
                File.Move(srcOverridePath, destStalePath, overwrite: true);
            }
        }

        if (assemblyRemovedUpstream)
            File.Delete(Path.Combine(overridesDir, ReconstructionAttributeStamper.AttributeFileName));

        FileOps.PruneEmptyDirectories(Path.Combine(datasetDir, "overrides"));
    }

    private static bool ContainsOpaqueDecompilerStub(string source) =>
        source.Contains("NoteDecompilerIssue", StringComparison.Ordinal) ||
        source.Contains("Error decompiling", StringComparison.Ordinal) ||
        source.Contains("ILSpy could not decompile", StringComparison.Ordinal);

    internal static string NormalizeDecompiled(string source)
    {
        var normalized = source.Replace("\r\n", "\n", StringComparison.Ordinal);
        var root = CSharpSyntaxTree.ParseText(normalized).GetRoot();
        return Cpp2IlAttributeStripper.Instance.Visit(root).ToFullString();
    }

    private sealed class Cpp2IlAttributeStripper : CSharpSyntaxRewriter
    {
        public static readonly Cpp2IlAttributeStripper Instance = new();

        public override SyntaxNode? VisitAttributeList(AttributeListSyntax node)
        {
            var kept = node.Attributes.Where(static a => !IsVolatileCpp2IlAttribute(a)).ToList();
            if (kept.Count == node.Attributes.Count)
                return node;
            if (kept.Count == 0)
                return null;
            return node.WithAttributes(SyntaxFactory.SeparatedList(kept));
        }

        private static bool IsVolatileCpp2IlAttribute(AttributeSyntax attr) =>
            attr.Name.ToString() is
                "Address" or "AddressAttribute" or "Cpp2ILInjected.Address" or "Cpp2ILInjected.AddressAttribute" or
                "Token" or "TokenAttribute" or "Cpp2ILInjected.Token" or "Cpp2ILInjected.TokenAttribute" or
                "FieldOffset" or "FieldOffsetAttribute" or "Cpp2ILInjected.FieldOffset" or "Cpp2ILInjected.FieldOffsetAttribute";
    }
}
