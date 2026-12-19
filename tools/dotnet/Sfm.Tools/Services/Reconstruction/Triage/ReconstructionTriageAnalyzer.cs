using JetBrains.Annotations;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Sfm.Tools.Services.Il2Cpp;
using Sfm.Tools.Services.Reconstruction.Analysis;
using Sfm.Tools.Services.Roslyn;
using Sfm.Common.Services;

namespace Sfm.Tools.Services.Reconstruction.Triage;

[UsedImplicitly(ImplicitUseTargetFlags.WithMembers)]
public sealed record TriageTypeEntry(
    string FullType,
    string RelativePath,
    int Tier,
    int Score,
    bool Reconstructable,
    string? Kind,
    int? RvaMethodCount,
    int CompileErrorCount,
    Dictionary<string, int> CompileErrorCodes,
    Dictionary<string, int> Artifacts,
    Cpp2IlRecoveryTypeInfo? RecoveryReport);

[UsedImplicitly(ImplicitUseTargetFlags.WithMembers)]
public sealed record TriageRecommendedTypes(
    List<string> Tier1,
    List<string> Tier2);

[UsedImplicitly(ImplicitUseTargetFlags.WithMembers)]
public sealed record TriageSummary(
    int TotalFiles,
    int ReconstructableTypes,
    int NonReconstructableSkipped,
    int Tier1Critical,
    int Tier2High,
    int Tier3Clean,
    int TotalCompileErrors,
    int TotalArtifactHits,
    int TotalRecoveryFlaggedMethods,
    Dictionary<string, int> CompileErrorsByCode,
    Dictionary<string, int> ArtifactsByRule,
    Dictionary<string, int> RecoveryIssuesByCode);

[UsedImplicitly(ImplicitUseTargetFlags.WithMembers)]
public sealed record TriageReport(
    string Assembly,
    string Backend,
    string ProjectPath,
    bool RecoveryReportUsed,
    bool Il2CppMetadataUsed,
    TriageSummary Summary,
    TriageRecommendedTypes RecommendedTypes,
    List<TriageTypeEntry> Types);

public sealed record TriageAnalysisOptions(
    string Assembly,
    string Backend,
    LoadedProject LoadedProject,
    IReadOnlyDictionary<string, Cpp2IlRecoveryTypeInfo>? RecoveryByMetadataType = null,
    Il2CppIndex? Il2CppIndex = null,
    bool IncludeClean = false,
    bool IncludeNonReconstructable = false,
    int? Top = null);

public sealed class ReconstructionTriageAnalyzer(ArtifactScanner artifactScanner)
{
    private static readonly HashSet<string> SkippedFileNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "AssemblyInfo.cs",
        "UnitySourceGeneratedAssemblyMonoScriptTypes_v1.cs",
        ReconstructionAttributeStamper.AttributeFileName,
    };

    private static readonly HashSet<string> CriticalArtifactRules = new(StringComparer.Ordinal)
    {
        ArtifactScanner.Rules.IlSpyError,
        ArtifactScanner.Rules.DecompilationFailed,
        ArtifactScanner.Rules.NoteDecompilerIssue,
        ArtifactScanner.Rules.UnmanagedMemoryLoad,
        ArtifactScanner.Rules.NullInitDeref,
        ArtifactScanner.Rules.NullReceiverCall,
        ArtifactScanner.Rules.DiscardedOut,
        ArtifactScanner.Rules.PtrDerefCast,
        ArtifactScanner.Rules.UnsafeArtifact,
        ArtifactScanner.Rules.MissingMethodThrow,
    };

    private static readonly HashSet<string> AccessibilityCascadeCompileCodes = new(StringComparer.Ordinal)
    {
        "CS0122",
        "CS1061",
    };

    private static readonly HashSet<string> SilentCSharpArtifactRules = new(StringComparer.Ordinal)
    {
        ArtifactScanner.Rules.ConstCondBranch,
        ArtifactScanner.Rules.EmptyIf,
    };

    private readonly ArtifactScanner _artifactScanner = artifactScanner;

    public TriageReport Analyze(TriageAnalysisOptions options)
    {
        var loaded = options.LoadedProject;
        var recoveryByMetadataType = options.RecoveryByMetadataType;
        var recoveryReportUsed = recoveryByMetadataType is not null;

        var il2CppMetaByMetadataType = options.Il2CppIndex is not null
            ? BuildIl2CppTypeMetadataMap(options.Il2CppIndex, options.Assembly)
            : null;
        var il2CppMetadataUsed = il2CppMetaByMetadataType is not null;

        var compileErrorsByPath = CollectCompileErrors(loaded.Compilation);

        var totalFiles = 0;
        var reconstructableCount = 0;
        var nonReconstructableSkipped = 0;
        var tier1Count = 0;
        var tier2Count = 0;
        var tier3Count = 0;
        var totalCompileErrors = 0;
        var totalArtifactHits = 0;
        var totalRecoveryFlagged = 0;

        var compileErrorsByCode = new Dictionary<string, int>(StringComparer.Ordinal);
        var artifactsByRule = new Dictionary<string, int>(StringComparer.Ordinal);
        var recoveryIssuesByCode = new Dictionary<string, int>(StringComparer.Ordinal);

        var allEntries = new List<TriageTypeEntry>();
        var matchedRecoveryKeys = new HashSet<string>(StringComparer.Ordinal);

        foreach (var (fullPath, tree) in loaded.TreesByFullPath.OrderBy(kv => kv.Key, StringComparer.Ordinal))
        {
            var fileName = Path.GetFileName(fullPath);
            if (SkippedFileNames.Contains(fileName))
                continue;

            totalFiles++;
            var relPath = PathSafety.GetRelativeUnixPath(loaded.ProjectDir, fullPath);
            var (declaredTypes, primarySyntaxKind) = ExtractTopLevelTypeInfo(tree);
            var primaryType = declaredTypes.Count > 0
                ? declaredTypes[0]
                : DeriveTypeNameFromPath(relPath);

            var metadataKeys = declaredTypes.Count > 0
                ? declaredTypes.Select(TypeNameHelper.ToMetadataName).Distinct(StringComparer.Ordinal).ToList()
                : [TypeNameHelper.ToMetadataName(primaryType),];

            // Aggregate Roslyn compile errors for this file
            var fileErrorCodes = new Dictionary<string, int>(StringComparer.Ordinal);
            var fileErrorCount = 0;
            if (compileErrorsByPath.TryGetValue(fullPath, out var diagCodes))
            {
                foreach (var (code, count) in diagCodes)
                {
                    fileErrorCodes[code] = count;
                    fileErrorCount += count;
                    Increment(compileErrorsByCode, code, count);
                }
            }

            // Static artifact & silent corruption patterns
            var sourceText = tree.GetText().ToString();
            var artifacts = _artifactScanner.ScanTriagePatterns(sourceText);
            var artifactHits = 0;
            foreach (var (rule, count) in artifacts)
            {
                artifactHits += count;
                Increment(artifactsByRule, rule, count);
            }

            // Cpp2IL recovery-report.json aggregation across all top-level types declared in this file
            Cpp2IlRecoveryTypeInfo? recoveryInfo = null;
            if (recoveryByMetadataType is not null)
            {
                var flagged = 0;
                var exceptions = 0;
                var imbalances = 0;
                var nativeEh = 0;
                var mergedIssues = new Dictionary<string, int>(StringComparer.Ordinal);
                foreach (var key in metadataKeys)
                {
                    if (!recoveryByMetadataType.TryGetValue(key, out var rec) || !matchedRecoveryKeys.Add(key))
                        continue;

                    flagged += rec.FlaggedMethods;
                    exceptions += rec.DecompilerExceptions;
                    imbalances += rec.StackImbalances;
                    nativeEh += rec.NativeEhHandlers;
                    foreach (var (code, count) in rec.Issues)
                    {
                        Increment(mergedIssues, code, count);
                        Increment(recoveryIssuesByCode, code, count);
                    }
                }

                if (flagged > 0 || exceptions > 0 || imbalances > 0 || nativeEh > 0 || mergedIssues.Count > 0)
                {
                    recoveryInfo = new Cpp2IlRecoveryTypeInfo(
                        flagged,
                        exceptions,
                        imbalances,
                        nativeEh,
                        SortDictionary(mergedIssues));
                    totalRecoveryFlagged += flagged;
                }
            }

            // IL2CPP metadata reconstructability (RVA method count + type kind)
            string? kind = null;
            int? rvaMethodCount = null;
            var reconstructable = true;
            if (il2CppMetaByMetadataType is not null)
            {
                var totalRva = 0;
                var matchedAny = false;
                var anyNonPureEnumOrInterface = false;
                foreach (var key in metadataKeys)
                {
                    if (!il2CppMetaByMetadataType.TryGetValue(key, out var meta))
                        continue;

                    matchedAny = true;
                    kind ??= meta.Kind;
                    totalRva += meta.RvaMethodCount;
                    if (!string.Equals(meta.Kind, "enum", StringComparison.OrdinalIgnoreCase) &&
                        !string.Equals(meta.Kind, "interface", StringComparison.OrdinalIgnoreCase))
                    {
                        anyNonPureEnumOrInterface = true;
                    }
                }

                if (matchedAny)
                {
                    rvaMethodCount = totalRva;
                    reconstructable = anyNonPureEnumOrInterface && totalRva > 0;
                }
            }
            else if (declaredTypes.Count > 0)
            {
                kind = primarySyntaxKind;
                reconstructable = !string.Equals(kind, "enum", StringComparison.OrdinalIgnoreCase) &&
                                  !string.Equals(kind, "interface", StringComparison.OrdinalIgnoreCase);
            }

            totalCompileErrors += fileErrorCount;
            totalArtifactHits += artifactHits;

            var hasHardCompileError = fileErrorCodes.Keys.Any(code => !AccessibilityCascadeCompileCodes.Contains(code));
            var hasCriticalArtifact = artifacts.Keys.Any(k => CriticalArtifactRules.Contains(k));
            var hasRecoveryCritical = recoveryInfo is not null && (
                recoveryInfo.DecompilerExceptions > 0 ||
                recoveryInfo.StackImbalances > 0 ||
                recoveryInfo.NativeEhHandlers > 0 ||
                recoveryInfo.Issues.Keys.Any(code =>
                    code is "MissingCallArgument" or "MissingReturnValue" or "CoalescedMultiFieldStore" ||
                    code.StartsWith("NotImplemented", StringComparison.Ordinal)));
            var hasRecoveryAny = recoveryInfo is { FlaggedMethods: > 0 } or { NativeEhHandlers: > 0 };

            var tier = hasHardCompileError || hasCriticalArtifact || hasRecoveryCritical
                ? 1
                : fileErrorCount > 0 || artifactHits > 0 || hasRecoveryAny
                    ? 2
                    : 3;

            var score = ComputeScore(tier, fileErrorCodes, artifacts, recoveryInfo);

            // Non-reconstructable types (enums/interfaces/zero-RVA PODs) are skipped unless they fail to compile.
            if (!reconstructable && fileErrorCount == 0)
            {
                nonReconstructableSkipped++;
                if (!options.IncludeNonReconstructable)
                    continue;
            }
            else
            {
                reconstructableCount++;
                switch (tier)
                {
                    case 1: tier1Count++; break;
                    case 2: tier2Count++; break;
                    default: tier3Count++; break;
                }
            }

            allEntries.Add(new TriageTypeEntry(
                primaryType,
                relPath,
                tier,
                score,
                reconstructable,
                kind,
                rvaMethodCount,
                fileErrorCount,
                SortDictionary(fileErrorCodes),
                SortDictionary(artifacts),
                recoveryInfo));
        }

        allEntries.Sort(static (a, b) =>
        {
            var cmp = a.Tier.CompareTo(b.Tier);
            if (cmp != 0) return cmp;
            cmp = b.Score.CompareTo(a.Score);
            if (cmp != 0) return cmp;
            return string.Compare(a.FullType, b.FullType, StringComparison.Ordinal);
        });

        var tier1List = allEntries
            .Where(e => e.Tier == 1 && (e.Reconstructable || e.CompileErrorCount > 0))
            .Select(e => e.FullType)
            .ToList();
        var tier2List = allEntries
            .Where(e => e.Tier == 2 && e.Reconstructable)
            .Select(e => e.FullType)
            .ToList();

        var filtered = options.IncludeClean
            ? allEntries.AsEnumerable()
            : allEntries.Where(e => e.Tier < 3);

        if (options.Top is > 0)
            filtered = filtered.Take(options.Top.Value);

        var summary = new TriageSummary(
            TotalFiles: totalFiles,
            ReconstructableTypes: reconstructableCount,
            NonReconstructableSkipped: nonReconstructableSkipped,
            Tier1Critical: tier1Count,
            Tier2High: tier2Count,
            Tier3Clean: tier3Count,
            TotalCompileErrors: totalCompileErrors,
            TotalArtifactHits: totalArtifactHits,
            TotalRecoveryFlaggedMethods: totalRecoveryFlagged,
            CompileErrorsByCode: SortDictionary(compileErrorsByCode),
            ArtifactsByRule: SortDictionary(artifactsByRule),
            RecoveryIssuesByCode: SortDictionary(recoveryIssuesByCode));

        return new TriageReport(
            Assembly: options.Assembly,
            Backend: options.Backend,
            ProjectPath: loaded.ProjectPath,
            RecoveryReportUsed: recoveryReportUsed,
            Il2CppMetadataUsed: il2CppMetadataUsed,
            Summary: summary,
            RecommendedTypes: new TriageRecommendedTypes(tier1List, tier2List),
            Types: filtered.ToList());
    }

    private static Dictionary<string, Il2CppTypeMeta> BuildIl2CppTypeMetadataMap(Il2CppIndex index, string assembly)
    {
        var map = new Dictionary<string, Il2CppTypeMeta>(StringComparer.Ordinal);
        var rows = index.GetAssemblyTypeSummaries(assembly);

        // First index all top-level rows, then roll up nested-type RVA method counts to their enclosing top-level type.
        var bySimpleName = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        var nestedRows = new List<Il2CppAssemblyTypeSummary>();

        foreach (var row in rows)
        {
            if (string.IsNullOrEmpty(row.Namespace) && row.Name.Contains('.'))
            {
                nestedRows.Add(row);
                continue;
            }

            var full = string.IsNullOrEmpty(row.Namespace) ? row.Name : $"{row.Namespace}.{row.Name}";
            var key = TypeNameHelper.ToMetadataName(full);
            if (!map.TryGetValue(key, out var existing))
            {
                map[key] = new Il2CppTypeMeta(row.Kind, row.RvaMethodCount);
            }
            else
            {
                map[key] = existing with { RvaMethodCount = existing.RvaMethodCount + row.RvaMethodCount };
            }

            var baseName = TypeNameHelper.StripGenericArgs(row.Name);
            if (!bySimpleName.TryGetValue(baseName, out var keys))
            {
                keys = [];
                bySimpleName[baseName] = keys;
            }

            if (!keys.Contains(key))
                keys.Add(key);
        }

        foreach (var nested in nestedRows)
        {
            if (nested.RvaMethodCount <= 0)
                continue;

            var firstDot = nested.Name.IndexOf('.');
            if (firstDot <= 0)
                continue;

            var outerBase = TypeNameHelper.StripGenericArgs(nested.Name[..firstDot]);
            if (!bySimpleName.TryGetValue(outerBase, out var outerKeys))
                continue;

            foreach (var key in outerKeys)
            {
                var existing = map[key];
                map[key] = existing with { RvaMethodCount = existing.RvaMethodCount + nested.RvaMethodCount };
            }
        }

        return map;
    }

    private static int ComputeScore(
        int tier,
        Dictionary<string, int> compileErrorCodes,
        Dictionary<string, int> artifacts,
        Cpp2IlRecoveryTypeInfo? recovery)
    {
        var hardCompileErrors = 0;
        var cascadeCompileErrors = 0;
        foreach (var (code, count) in compileErrorCodes)
        {
            if (AccessibilityCascadeCompileCodes.Contains(code))
                cascadeCompileErrors += count;
            else
                hardCompileErrors += count;
        }

        var criticalArtifacts = 0;
        var silentCSharp = 0;
        var totalArtifacts = 0;
        foreach (var (rule, count) in artifacts)
        {
            totalArtifacts += count;
            if (CriticalArtifactRules.Contains(rule))
                criticalArtifacts += count;
            else if (SilentCSharpArtifactRules.Contains(rule))
                silentCSharp += count;
        }

        var exceptions = recovery?.DecompilerExceptions ?? 0;
        var imbalances = recovery?.StackImbalances ?? 0;
        var nativeEh = recovery?.NativeEhHandlers ?? 0;
        var uninitReads = 0;
        var missingArgsOrRets = 0;
        var coalesced = 0;
        var notImplemented = 0;
        var totalReportIssues = 0;

        if (recovery is not null)
        {
            foreach (var (code, count) in recovery.Issues)
            {
                totalReportIssues += count;
                if (code == "UninitializedLocalRead")
                    uninitReads += count;
                else if (code is "MissingCallArgument" or "MissingReturnValue")
                    missingArgsOrRets += count;
                else if (code == "CoalescedMultiFieldStore")
                    coalesced += count;
                else if (code.StartsWith("NotImplemented", StringComparison.Ordinal))
                    notImplemented += count;
            }
        }

        if (tier == 1)
        {
            return exceptions * 50
                   + imbalances * 30
                   + hardCompileErrors * 20
                   + nativeEh * 15
                   + missingArgsOrRets * 12
                   + criticalArtifacts * 10
                   + coalesced * 8
                   + notImplemented * 8
                   + silentCSharp * 5
                   + cascadeCompileErrors * 2
                   + totalArtifacts;
        }

        if (tier == 2)
        {
            return uninitReads * 4
                   + cascadeCompileErrors * 2
                   + totalArtifacts * 2
                   + totalReportIssues;
        }

        return 0;
    }

    private static Dictionary<string, Dictionary<string, int>> CollectCompileErrors(CSharpCompilation compilation)
    {
        var byPath = new Dictionary<string, Dictionary<string, int>>(StringComparer.Ordinal);
        foreach (var diag in compilation.GetDiagnostics())
        {
            if (diag.Severity != DiagnosticSeverity.Error)
                continue;

            var path = diag.Location.SourceTree?.FilePath;
            if (string.IsNullOrEmpty(path))
                continue;

            if (!byPath.TryGetValue(path, out var codes))
            {
                codes = new Dictionary<string, int>(StringComparer.Ordinal);
                byPath[path] = codes;
            }

            Increment(codes, diag.Id);
        }

        return byPath;
    }

    private static (List<string> Types, string? PrimaryKind) ExtractTopLevelTypeInfo(SyntaxTree tree)
    {
        var types = new List<string>();
        string? primaryKind = null;
        foreach (var (decl, ns, name, typeParams) in RoslynSymbolHelper.EnumerateTopLevelTypeDeclarations(tree.GetRoot()))
        {
            primaryKind ??= decl switch
            {
                ClassDeclarationSyntax => "class",
                StructDeclarationSyntax => "struct",
                RecordDeclarationSyntax => "record",
                EnumDeclarationSyntax => "enum",
                InterfaceDeclarationSyntax => "interface",
                DelegateDeclarationSyntax => "delegate",
                _ => null,
            };

            var genericName = typeParams is { Parameters.Count: > 0 }
                ? $"{name}<{string.Join(", ", typeParams.Parameters.Select(p => p.Identifier.ValueText))}>"
                : name;
            types.Add(string.IsNullOrEmpty(ns) ? genericName : $"{ns}.{genericName}");
        }

        return (types, primaryKind);
    }

    private static string DeriveTypeNameFromPath(string relativePath)
    {
        var withoutExt = relativePath.EndsWith(".cs", StringComparison.OrdinalIgnoreCase)
            ? relativePath[..^3]
            : relativePath;
        return withoutExt.Replace('/', '.');
    }

    private static void Increment(Dictionary<string, int> dict, string key, int delta = 1)
    {
        if (delta <= 0)
            return;
        dict[key] = dict.TryGetValue(key, out var existing) ? existing + delta : delta;
    }

    private static Dictionary<string, int> SortDictionary(Dictionary<string, int> source) =>
        source
            .OrderBy(kv => kv.Key, StringComparer.Ordinal)
            .ToDictionary(kv => kv.Key, kv => kv.Value, StringComparer.Ordinal);

    private readonly record struct Il2CppTypeMeta(string Kind, int RvaMethodCount);
}
