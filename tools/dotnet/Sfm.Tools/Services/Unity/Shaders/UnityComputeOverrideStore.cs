using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using JetBrains.Annotations;
using Sfm.Common.Services;
using Sfm.Tools.Services.Unity.Project;
using Sfm.Tools.Services.Unity.Yaml;

namespace Sfm.Tools.Services.Unity.Shaders;

[UsedImplicitly(ImplicitUseTargetFlags.WithMembers)]
public sealed record ReconstructedComputeSidecar(
    string ComputeName,
    string Slug,
    string? Guid,
    string? AssetPath,
    string ComputeGuid,
    string SourceSha256,
    string? Model = null,
    string? Run = null,
    string? VerifiedAt = null);

public sealed record ComputeOverrideEntry(
    string ComputePath,
    string SidecarPath,
    ReconstructedComputeSidecar Sidecar);

public enum ComputeOverrideStatus
{
    Valid,
    Stale,
    MissingUpstream,
    MissingAsset,
}

public sealed record ComputeOverrideInspection(
    ComputeOverrideEntry Entry,
    ComputeOverrideStatus Status,
    UnityComputeDbRecord? DbRecord,
    string? MissingAssetPath = null);

[UsedImplicitly(ImplicitUseTargetFlags.WithMembers)]
public sealed record RemainingDummyCompute(
    string ComputeName,
    string AssetPath,
    string? Guid);

[UsedImplicitly(ImplicitUseTargetFlags.WithMembers)]
public sealed record ProjectComputeInfo(
    string ComputeName,
    string AssetPath,
    string FullPath,
    string? Guid,
    bool IsDummy);

[UsedImplicitly(ImplicitUseTargetFlags.WithMembers)]
public sealed record ProjectComputeScanResult(
    string ProjectDir,
    string? StaleDir,
    List<ProjectComputeInfo> Computes,
    List<string> DummyComputeNames,
    List<RemainingDummyCompute> DummyComputes);

[UsedImplicitly(ImplicitUseTargetFlags.WithMembers)]
public sealed record ComputeOverlayResult(
    int OverlaidCount,
    List<string> OverlaidAssetPaths,
    List<string> SkippedUpmProvided,
    List<string> UnmatchedOverrides);

internal sealed class UnityComputeOverrideStore
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    public static string ResolveComputesDirFromShaderOverrides(string shaderOverridesDir)
    {
        var trimmed = Path.TrimEndingDirectorySeparator(Path.GetFullPath(shaderOverridesDir));
        var parent = Path.GetDirectoryName(trimmed) ?? trimmed;
        return Path.Combine(parent, "computes");
    }

    public static string ResolveStaleDir(string computesDir)
    {
        var trimmed = Path.TrimEndingDirectorySeparator(Path.GetFullPath(computesDir));
        var parent = Path.GetDirectoryName(trimmed) ?? trimmed;
        return Path.Combine(parent, "stale-computes");
    }

    public static string DeriveComputeGuid(string seed)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes($"sfm-reconstructed-compute:{seed}"));
        return Convert.ToHexStringLower(hash.AsSpan(0, 16));
    }

    public static string BuildComputeMetaContent(string computeGuid) =>
        $"""
        fileFormatVersion: 2
        guid: {computeGuid}
        ComputeShaderImporter:
          currentAPIMask: 2228228
          userData: 
          assetBundleName: 
          assetBundleVariant: 
        """ + "\n";

    public List<ComputeOverrideEntry> LoadOverrides(string computesDir)
    {
        var fullDir = Path.GetFullPath(computesDir);
        if (!Directory.Exists(fullDir))
            return [];

        var entries = new List<ComputeOverrideEntry>();
        foreach (var jsonPath in Directory.EnumerateFiles(fullDir, "*.json", SearchOption.TopDirectoryOnly)
                     .OrderBy(p => p, StringComparer.Ordinal))
        {
            var sidecar = ReadSidecar(jsonPath);
            var computePath = Path.ChangeExtension(jsonPath, ".compute");
            if (!File.Exists(computePath))
            {
                throw new FileNotFoundException(
                    $"Compute override sidecar '{jsonPath}' is missing its companion .compute file '{computePath}'.",
                    computePath);
            }

            entries.Add(new ComputeOverrideEntry(computePath, jsonPath, sidecar));
        }

        return entries;
    }

    public ReconstructedComputeSidecar ReadSidecar(string sidecarPath)
    {
        var text = File.ReadAllText(sidecarPath);
        var sidecar = JsonSerializer.Deserialize<ReconstructedComputeSidecar>(text, JsonOptions)
                      ?? throw new InvalidDataException($"Compute override sidecar '{sidecarPath}' deserialized to null.");
        if (string.IsNullOrWhiteSpace(sidecar.ComputeName))
            throw new InvalidDataException($"Compute override sidecar '{sidecarPath}' is missing required 'computeName'.");
        if (string.IsNullOrWhiteSpace(sidecar.SourceSha256))
            throw new InvalidDataException($"Compute override sidecar '{sidecarPath}' is missing required 'sourceSha256'.");
        return sidecar;
    }

    public void WriteSidecar(string sidecarPath, ReconstructedComputeSidecar sidecar)
    {
        var json = JsonSerializer.Serialize(sidecar, JsonOptions) + "\n";
        FileOps.WriteAllTextUtf8(sidecarPath, json);
    }

    public List<ComputeOverrideInspection> InspectOverrides(
        IReadOnlyList<ComputeOverrideEntry> entries,
        string unityDbPath,
        string exportedProjectDir)
    {
        var dbByName = new Dictionary<string, List<UnityComputeDbRecord>>(StringComparer.Ordinal);
        foreach (var rec in UnityComputeIndexRepository.QueryComputeRecords(unityDbPath))
        {
            if (!dbByName.TryGetValue(rec.Name, out var list))
            {
                list = [];
                dbByName[rec.Name] = list;
            }

            list.Add(rec);
        }

        var shaCache = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        string? TryGetSha(string fullAssetPath)
        {
            if (!File.Exists(fullAssetPath))
                return null;
            if (!shaCache.TryGetValue(fullAssetPath, out var sha))
            {
                sha = UnityComputeHash.ComputeSourceSha256FromFile(fullAssetPath);
                shaCache[fullAssetPath] = sha;
            }

            return sha;
        }

        var results = new List<ComputeOverrideInspection>(entries.Count);
        foreach (var entry in entries)
        {
            if (!dbByName.TryGetValue(entry.Sidecar.ComputeName, out var candidates) || candidates.Count == 0)
            {
                results.Add(new ComputeOverrideInspection(entry, ComputeOverrideStatus.MissingUpstream, null));
                continue;
            }

            // Priority 1: exact SourceSha256 match across all candidates
            UnityComputeDbRecord? shaMatch = null;
            foreach (var cand in candidates)
            {
                var fullPath = Path.Combine(exportedProjectDir, cand.AssetPath.Replace('/', Path.DirectorySeparatorChar));
                var sha = TryGetSha(fullPath);
                if (sha is not null && string.Equals(sha, entry.Sidecar.SourceSha256, StringComparison.OrdinalIgnoreCase))
                {
                    shaMatch = cand;
                    break;
                }
            }

            if (shaMatch is not null)
            {
                results.Add(new ComputeOverrideInspection(entry, ComputeOverrideStatus.Valid, shaMatch));
                continue;
            }

            // Priority 2: Guid -> Priority 3: AssetPath -> Priority 4: sole candidate
            UnityComputeDbRecord? matched = null;
            if (!string.IsNullOrWhiteSpace(entry.Sidecar.Guid))
            {
                matched = candidates.FirstOrDefault(c =>
                    string.Equals(c.Guid, entry.Sidecar.Guid, StringComparison.OrdinalIgnoreCase));
            }

            if (matched is null && !string.IsNullOrWhiteSpace(entry.Sidecar.AssetPath))
            {
                var norm = entry.Sidecar.AssetPath.Replace('\\', '/');
                matched = candidates.FirstOrDefault(c =>
                    string.Equals(c.AssetPath, norm, StringComparison.OrdinalIgnoreCase));
            }

            if (matched is null && candidates.Count == 1)
                matched = candidates[0];

            if (matched is null)
            {
                results.Add(new ComputeOverrideInspection(entry, ComputeOverrideStatus.Stale, null));
                continue;
            }

            var matchedFullPath = Path.Combine(exportedProjectDir, matched.AssetPath.Replace('/', Path.DirectorySeparatorChar));
            var matchedSha = TryGetSha(matchedFullPath);
            if (matchedSha is null)
            {
                results.Add(new ComputeOverrideInspection(entry, ComputeOverrideStatus.MissingAsset, matched, matchedFullPath));
                continue;
            }

            var status = string.Equals(matchedSha, entry.Sidecar.SourceSha256, StringComparison.OrdinalIgnoreCase)
                ? ComputeOverrideStatus.Valid
                : ComputeOverrideStatus.Stale;
            results.Add(new ComputeOverrideInspection(entry, status, matched));
        }

        return results;
    }

    public ProjectComputeScanResult ScanProjectComputes(string projectDir, string? computesDir = null)
    {
        var fullProjectDir = Path.GetFullPath(projectDir);
        var assetsDir = Path.Combine(fullProjectDir, "Assets");
        var staleDir = string.IsNullOrWhiteSpace(computesDir) ? null : ResolveStaleDir(computesDir);
        if (!Directory.Exists(assetsDir))
            return new ProjectComputeScanResult(fullProjectDir, staleDir, [], [], []);

        var computes = new List<ProjectComputeInfo>();
        var dummyNames = new HashSet<string>(StringComparer.Ordinal);
        var dummyList = new List<RemainingDummyCompute>();

        foreach (var file in Directory.EnumerateFiles(assetsDir, "*.asset", SearchOption.AllDirectories)
                     .OrderBy(p => p, StringComparer.Ordinal))
        {
            if (!UnityAssetIndexer.TryInspectComputeAsset(file, out var computeName))
                continue;

            var rel = PathSafety.GetRelativeUnixPath(fullProjectDir, file);
            var guid = UnityMetaFileHelper.TryReadGuid(file + ".meta");
            computes.Add(new ProjectComputeInfo(computeName, rel, file, guid, IsDummy: true));
            dummyNames.Add(computeName);
            dummyList.Add(new RemainingDummyCompute(computeName, rel, guid));
        }

        foreach (var file in Directory.EnumerateFiles(assetsDir, "*.compute", SearchOption.AllDirectories)
                     .OrderBy(p => p, StringComparer.Ordinal))
        {
            var rel = PathSafety.GetRelativeUnixPath(fullProjectDir, file);
            var guid = UnityMetaFileHelper.TryReadGuid(file + ".meta");
            var name = Path.GetFileNameWithoutExtension(file);
            computes.Add(new ProjectComputeInfo(name, rel, file, guid, IsDummy: false));
        }

        return new ProjectComputeScanResult(
            fullProjectDir,
            staleDir,
            computes,
            dummyNames.OrderBy(n => n, StringComparer.Ordinal).ToList(),
            dummyList);
    }

    public ComputeOverlayResult OverlayIntoProject(
        string projectDir,
        string computesDir,
        string? unityDbPath,
        string? exportedProjectDir,
        bool dryRun)
    {
        var entries = LoadOverrides(computesDir);
        if (entries.Count == 0)
            return new ComputeOverlayResult(0, [], [], []);

        if (!string.IsNullOrWhiteSpace(unityDbPath) && File.Exists(unityDbPath) &&
            !string.IsNullOrWhiteSpace(exportedProjectDir) && Directory.Exists(exportedProjectDir))
        {
            ValidateOverridesAgainstDatabase(entries, unityDbPath, exportedProjectDir);
        }

        var fullProjectDir = Path.GetFullPath(projectDir);
        var assetsDir = Path.Combine(fullProjectDir, "Assets");
        if (!Directory.Exists(assetsDir))
            return new ComputeOverlayResult(0, [], [], entries.Select(e => e.Sidecar.ComputeName).ToList());

        var upmComputes = CollectUpmComputeStems(fullProjectDir);
        var scan = ScanProjectComputes(fullProjectDir, computesDir);
        var dummies = scan.Computes.Where(c => c.IsDummy).ToList();

        var byGuid = new Dictionary<string, ProjectComputeInfo>(StringComparer.OrdinalIgnoreCase);
        var byAssetPath = new Dictionary<string, ProjectComputeInfo>(StringComparer.OrdinalIgnoreCase);
        var byStem = new Dictionary<string, List<ProjectComputeInfo>>(StringComparer.OrdinalIgnoreCase);

        foreach (var d in dummies)
        {
            byAssetPath.TryAdd(d.AssetPath, d);
            if (!string.IsNullOrWhiteSpace(d.Guid))
                byGuid.TryAdd(d.Guid, d);
            var stem = Path.GetFileNameWithoutExtension(d.FullPath);
            if (!byStem.TryGetValue(stem, out var list))
            {
                list = [];
                byStem[stem] = list;
            }

            list.Add(d);
        }

        var overlaid = new List<string>();
        var skippedUpm = new List<string>();
        var unmatched = new List<string>();

        foreach (var entry in entries)
        {
            var sidecar = entry.Sidecar;
            var targetDummy = ResolveTargetDummy(sidecar, byGuid, byAssetPath, byStem);
            if (targetDummy is null || !PathSafety.IsWithinRoot(assetsDir, targetDummy.FullPath))
            {
                unmatched.Add(sidecar.Slug);
                continue;
            }

            var stem = Path.GetFileNameWithoutExtension(targetDummy.FullPath);
            if (upmComputes.Contains(stem))
            {
                skippedUpm.Add(targetDummy.AssetPath);
                continue;
            }

            var targetDir = Path.GetDirectoryName(targetDummy.FullPath)!;
            var computeDest = Path.Combine(targetDir, $"{stem}.compute");
            var metaDest = computeDest + ".meta";
            var computeGuid = !string.IsNullOrWhiteSpace(sidecar.ComputeGuid)
                ? sidecar.ComputeGuid
                : DeriveComputeGuid(sidecar.Guid ?? targetDummy.Guid ?? sidecar.Slug);

            if (!dryRun)
            {
                FileOps.CopyFileIfChanged(entry.ComputePath, computeDest);
                if (!File.Exists(metaDest))
                    FileOps.WriteAllTextUtf8(metaDest, BuildComputeMetaContent(computeGuid));
            }

            overlaid.Add(PathSafety.GetRelativeUnixPath(fullProjectDir, computeDest));
        }

        return new ComputeOverlayResult(overlaid.Count, overlaid, skippedUpm, unmatched);
    }

    public List<RemainingDummyCompute> FindRemainingDummyComputes(string projectDir) =>
        ScanProjectComputes(projectDir).DummyComputes;

    private static HashSet<string> CollectUpmComputeStems(string projectDir)
    {
        var stems = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var root in new[] { Path.Combine(projectDir, "Packages"), Path.Combine(projectDir, "Library", "PackageCache") })
        {
            if (!Directory.Exists(root))
                continue;
            foreach (var file in Directory.EnumerateFiles(root, "*.compute", SearchOption.AllDirectories))
                stems.Add(Path.GetFileNameWithoutExtension(file));
        }

        return stems;
    }

    private static ProjectComputeInfo? ResolveTargetDummy(
        ReconstructedComputeSidecar sidecar,
        IReadOnlyDictionary<string, ProjectComputeInfo> byGuid,
        IReadOnlyDictionary<string, ProjectComputeInfo> byAssetPath,
        IReadOnlyDictionary<string, List<ProjectComputeInfo>> byStem)
    {
        if (!string.IsNullOrWhiteSpace(sidecar.Guid) && byGuid.TryGetValue(sidecar.Guid, out var guidHit))
            return guidHit;

        if (!string.IsNullOrWhiteSpace(sidecar.AssetPath))
        {
            var norm = sidecar.AssetPath.Replace('\\', '/');
            if (byAssetPath.TryGetValue(norm, out var pathHit))
                return pathHit;
        }

        if (byStem.TryGetValue(sidecar.ComputeName, out var stemHits) && stemHits.Count == 1)
            return stemHits[0];

        return null;
    }

    private void ValidateOverridesAgainstDatabase(
        IReadOnlyList<ComputeOverrideEntry> entries,
        string unityDbPath,
        string exportedProjectDir)
    {
        var problems = new List<string>();
        foreach (var inspection in InspectOverrides(entries, unityDbPath, exportedProjectDir))
        {
            var label = inspection.Entry.Sidecar.Slug;
            switch (inspection.Status)
            {
                case ComputeOverrideStatus.MissingUpstream:
                    problems.Add($"'{label}' (absent from current unity-assets.sqlite)");
                    break;
                case ComputeOverrideStatus.MissingAsset:
                    problems.Add($"'{label}' (missing asset '{inspection.MissingAssetPath}')");
                    break;
                case ComputeOverrideStatus.Stale:
                    problems.Add($"'{label}' (sourceSha256 mismatch)");
                    break;
            }
        }

        if (problems.Count > 0)
        {
            throw new InvalidOperationException(
                $"Stale or missing compute override(s) for current unity-assets baseline: {string.Join(", ", problems)}. " +
                "Run 'sfm-tools unity migrate-computes' first.");
        }
    }
}
