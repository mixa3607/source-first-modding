using System.Text.Json;
using System.Text.Json.Serialization;
using JetBrains.Annotations;
using Sfm.Common.Services;
using Sfm.Tools.Services.Unity.Project;
using Sfm.Tools.Services.Unity.Yaml;

namespace Sfm.Tools.Services.Unity.Shaders;

[UsedImplicitly(ImplicitUseTargetFlags.WithMembers)]
public sealed record ReconstructedShaderSidecar(
    string ShaderName,
    string Slug,
    string? Guid,
    string? AssetPath,
    string SourceSha256,
    string? Model = null,
    string? Run = null,
    string? VerifiedAt = null);

public sealed record ShaderOverrideEntry(
    string ShaderPath,
    string SidecarPath,
    ReconstructedShaderSidecar Sidecar);

public enum ShaderOverrideStatus
{
    Valid,
    Stale,
    MissingUpstream,
    MissingDump,
}

public sealed record ShaderOverrideInspection(
    ShaderOverrideEntry Entry,
    ShaderOverrideStatus Status,
    UnityShaderDbRecord? DbRecord,
    string? MissingDumpPath = null);

[UsedImplicitly(ImplicitUseTargetFlags.WithMembers)]
public sealed record RemainingDummyShader(
    string ShaderName,
    string AssetPath,
    string? Guid);

[UsedImplicitly(ImplicitUseTargetFlags.WithMembers)]
public sealed record ProjectShaderInfo(
    string ShaderName,
    string AssetPath,
    string FullPath,
    string? Guid,
    bool IsDummy);

[UsedImplicitly(ImplicitUseTargetFlags.WithMembers)]
public sealed record ProjectShaderScanResult(
    string ProjectDir,
    string? StaleDir,
    List<ProjectShaderInfo> Shaders,
    List<string> DummyShaderNames,
    List<RemainingDummyShader>? DummyShaders = null);

[UsedImplicitly(ImplicitUseTargetFlags.WithMembers)]
public sealed record ShaderOverlayResult(
    int OverlaidCount,
    List<string> OverlaidAssetPaths,
    List<string> UnmatchedOverrides);

internal sealed class UnityShaderOverrideStore
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    public static string ResolveStaleDir(string overridesDir)
    {
        var trimmed = Path.TrimEndingDirectorySeparator(Path.GetFullPath(overridesDir));
        var parent = Path.GetDirectoryName(trimmed) ?? trimmed;
        return Path.Combine(parent, "stale");
    }

    public List<ShaderOverrideEntry> LoadOverrides(string overridesDir)
    {
        var fullDir = Path.GetFullPath(overridesDir);
        if (!Directory.Exists(fullDir))
            return [];

        var entries = new List<ShaderOverrideEntry>();
        foreach (var jsonPath in Directory.EnumerateFiles(fullDir, "*.json", SearchOption.TopDirectoryOnly)
                     .OrderBy(p => p, StringComparer.Ordinal))
        {
            var sidecar = ReadSidecar(jsonPath);
            var shaderPath = Path.ChangeExtension(jsonPath, ".shader");
            if (!File.Exists(shaderPath))
            {
                throw new FileNotFoundException(
                    $"Shader override sidecar '{jsonPath}' is missing its companion shader file '{shaderPath}'.",
                    shaderPath);
            }

            entries.Add(new ShaderOverrideEntry(shaderPath, jsonPath, sidecar));
        }

        return entries;
    }

    public ReconstructedShaderSidecar ReadSidecar(string sidecarPath)
    {
        var text = File.ReadAllText(sidecarPath);
        var sidecar = JsonSerializer.Deserialize<ReconstructedShaderSidecar>(text, JsonOptions)
                      ?? throw new InvalidDataException($"Shader override sidecar '{sidecarPath}' deserialized to null.");
        if (string.IsNullOrWhiteSpace(sidecar.ShaderName))
            throw new InvalidDataException($"Shader override sidecar '{sidecarPath}' is missing required 'shaderName'.");
        if (string.IsNullOrWhiteSpace(sidecar.SourceSha256))
            throw new InvalidDataException($"Shader override sidecar '{sidecarPath}' is missing required 'sourceSha256'.");
        return sidecar;
    }

    public void WriteSidecar(string sidecarPath, ReconstructedShaderSidecar sidecar)
    {
        var json = JsonSerializer.Serialize(sidecar, JsonOptions) + "\n";
        FileOps.WriteAllTextUtf8(sidecarPath, json);
    }

    public List<ShaderOverrideInspection> InspectOverrides(
        IReadOnlyList<ShaderOverrideEntry> entries,
        string unityDbPath,
        string primaryRoot)
    {
        var dbByName = new Dictionary<string, List<UnityShaderDbRecord>>(StringComparer.Ordinal);
        foreach (var rec in UnityShaderIndexRepository.QueryShaderRecords(unityDbPath, primaryRoot))
        {
            if (!dbByName.TryGetValue(rec.Name, out var list))
            {
                list = [];
                dbByName[rec.Name] = list;
            }

            list.Add(rec);
        }

        var shaCache = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        string? TryGetSha(string fullJsonPath)
        {
            if (!File.Exists(fullJsonPath))
                return null;
            if (!shaCache.TryGetValue(fullJsonPath, out var sha))
            {
                sha = UnityShaderHash.ComputeSourceSha256FromFile(fullJsonPath);
                shaCache[fullJsonPath] = sha;
            }

            return sha;
        }

        var results = new List<ShaderOverrideInspection>(entries.Count);
        foreach (var entry in entries)
        {
            if (!dbByName.TryGetValue(entry.Sidecar.ShaderName, out var candidates) || candidates.Count == 0)
            {
                results.Add(new ShaderOverrideInspection(entry, ShaderOverrideStatus.MissingUpstream, null));
                continue;
            }

            // Priority 1: exact SourceSha256 match across all candidates with an existing dump
            UnityShaderDbRecord? shaMatch = null;
            foreach (var cand in candidates)
            {
                var fullJson = Path.Combine(primaryRoot, cand.JsonPath);
                var sha = TryGetSha(fullJson);
                if (sha is not null && string.Equals(sha, entry.Sidecar.SourceSha256, StringComparison.OrdinalIgnoreCase))
                {
                    shaMatch = cand;
                    break;
                }
            }

            if (shaMatch is not null)
            {
                results.Add(new ShaderOverrideInspection(entry, ShaderOverrideStatus.Valid, shaMatch));
                continue;
            }

            // Priority 2: Guid -> Priority 3: AssetPath -> Priority 4: sole candidate
            UnityShaderDbRecord? matched = null;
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
                results.Add(new ShaderOverrideInspection(entry, ShaderOverrideStatus.Stale, null));
                continue;
            }

            var fullJsonPath = Path.Combine(primaryRoot, matched.JsonPath);
            var currentSha = TryGetSha(fullJsonPath);
            if (currentSha is null)
            {
                results.Add(new ShaderOverrideInspection(entry, ShaderOverrideStatus.MissingDump, matched, fullJsonPath));
                continue;
            }

            var status = string.Equals(currentSha, entry.Sidecar.SourceSha256, StringComparison.OrdinalIgnoreCase)
                ? ShaderOverrideStatus.Valid
                : ShaderOverrideStatus.Stale;
            results.Add(new ShaderOverrideInspection(entry, status, matched));
        }

        return results;
    }

    public ProjectShaderScanResult ScanProjectShaders(string projectDir, string? overridesDir = null)
    {
        var fullProjectDir = Path.GetFullPath(projectDir);
        var assetsDir = Path.Combine(fullProjectDir, "Assets");
        var staleDir = string.IsNullOrWhiteSpace(overridesDir) ? null : ResolveStaleDir(overridesDir);
        if (!Directory.Exists(assetsDir))
            return new ProjectShaderScanResult(fullProjectDir, staleDir, [], [], []);

        var shaders = new List<ProjectShaderInfo>();
        var dummyNames = new HashSet<string>(StringComparer.Ordinal);
        var dummyShaders = new List<RemainingDummyShader>();

        foreach (var file in Directory.EnumerateFiles(assetsDir, "*.shader", SearchOption.AllDirectories)
                     .OrderBy(p => p, StringComparer.Ordinal))
        {
            var rel = PathSafety.GetRelativeUnixPath(fullProjectDir, file);
            var guid = UnityMetaFileHelper.TryReadGuid(file + ".meta");
            if (!UnityAssetIndexer.TryInspectShader(file, out var shaderName, out var isDummy))
                continue;

            shaders.Add(new ProjectShaderInfo(shaderName, rel, file, guid, isDummy));
            if (isDummy)
            {
                dummyNames.Add(shaderName);
                dummyShaders.Add(new RemainingDummyShader(shaderName, rel, guid));
            }
        }

        return new ProjectShaderScanResult(
            fullProjectDir,
            staleDir,
            shaders,
            dummyNames.OrderBy(n => n, StringComparer.Ordinal).ToList(),
            dummyShaders);
    }

    public ShaderOverlayResult OverlayIntoProject(
        string projectDir,
        string overridesDir,
        string? unityDbPath,
        string? primaryRoot,
        bool dryRun)
    {
        var entries = LoadOverrides(overridesDir);
        if (entries.Count == 0)
            return new ShaderOverlayResult(0, [], []);

        if (!string.IsNullOrWhiteSpace(unityDbPath) && File.Exists(unityDbPath))
        {
            var resolvedPrimaryRoot = !string.IsNullOrWhiteSpace(primaryRoot)
                ? primaryRoot
                : Path.GetDirectoryName(Path.GetFullPath(unityDbPath))!;
            ValidateOverridesAgainstDatabase(entries, unityDbPath, resolvedPrimaryRoot);
        }

        var fullProjectDir = Path.GetFullPath(projectDir);
        var assetsDir = Path.Combine(fullProjectDir, "Assets");
        if (!Directory.Exists(assetsDir))
            return new ShaderOverlayResult(0, [], entries.Select(e => e.Sidecar.ShaderName).ToList());

        var byGuid = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var byAssetPath = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var byName = new Dictionary<string, List<string>>(StringComparer.Ordinal);

        foreach (var file in Directory.EnumerateFiles(assetsDir, "*.shader", SearchOption.AllDirectories)
                     .OrderBy(p => p, StringComparer.Ordinal))
        {
            var rel = PathSafety.GetRelativeUnixPath(fullProjectDir, file);
            byAssetPath.TryAdd(rel, file);

            if (UnityMetaFileHelper.TryReadGuid(file + ".meta") is { } guid)
                byGuid.TryAdd(guid, file);

            if (UnityAssetIndexer.TryInspectShader(file, out var shaderName, out _))
            {
                if (!byName.TryGetValue(shaderName, out var list))
                {
                    list = [];
                    byName[shaderName] = list;
                }

                list.Add(file);
            }
        }

        var nameCounts = entries
            .GroupBy(e => e.Sidecar.ShaderName, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.Count(), StringComparer.Ordinal);

        var overlaid = new List<string>();
        var unmatched = new List<string>();

        foreach (var entry in entries)
        {
            var target = ResolveTargetShaderFile(entry.Sidecar, byGuid, byAssetPath, byName);
            if (target is null || !PathSafety.IsWithinRoot(assetsDir, target))
            {
                var label = nameCounts[entry.Sidecar.ShaderName] > 1
                    ? entry.Sidecar.Slug
                    : entry.Sidecar.ShaderName;
                unmatched.Add(label);
                continue;
            }

            if (!dryRun)
                FileOps.CopyFileIfChanged(entry.ShaderPath, target);

            overlaid.Add(PathSafety.GetRelativeUnixPath(fullProjectDir, target));
        }

        return new ShaderOverlayResult(overlaid.Count, overlaid, unmatched);
    }

    public List<RemainingDummyShader> FindRemainingDummyShaders(string projectDir) =>
        ScanProjectShaders(projectDir)
            .Shaders
            .Where(s => s.IsDummy)
            .Select(s => new RemainingDummyShader(s.ShaderName, s.AssetPath, s.Guid))
            .ToList();

    private void ValidateOverridesAgainstDatabase(
        IReadOnlyList<ShaderOverrideEntry> entries,
        string unityDbPath,
        string primaryRoot)
    {
        var nameCounts = entries
            .GroupBy(e => e.Sidecar.ShaderName, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.Count(), StringComparer.Ordinal);
        var problems = new List<string>();
        foreach (var inspection in InspectOverrides(entries, unityDbPath, primaryRoot))
        {
            var sidecar = inspection.Entry.Sidecar;
            var name = nameCounts[sidecar.ShaderName] > 1 ? sidecar.Slug : sidecar.ShaderName;
            switch (inspection.Status)
            {
                case ShaderOverrideStatus.MissingUpstream:
                    problems.Add($"'{name}' (absent from current unity-assets.sqlite)");
                    break;
                case ShaderOverrideStatus.MissingDump:
                    problems.Add($"'{name}' (missing dump '{inspection.MissingDumpPath}')");
                    break;
                case ShaderOverrideStatus.Stale:
                    problems.Add($"'{name}' (sourceSha256 mismatch)");
                    break;
            }
        }

        if (problems.Count > 0)
        {
            throw new InvalidOperationException(
                $"Stale or missing shader override(s) for current unity-assets baseline: {string.Join(", ", problems)}. " +
                "Run 'sfm-tools unity migrate-shaders' first.");
        }
    }

    private static string? ResolveTargetShaderFile(
        ReconstructedShaderSidecar sidecar,
        IReadOnlyDictionary<string, string> byGuid,
        IReadOnlyDictionary<string, string> byAssetPath,
        IReadOnlyDictionary<string, List<string>> byName)
    {
        if (!string.IsNullOrWhiteSpace(sidecar.Guid) && byGuid.TryGetValue(sidecar.Guid, out var byGuidHit))
            return byGuidHit;

        if (!string.IsNullOrWhiteSpace(sidecar.AssetPath))
        {
            var normalized = sidecar.AssetPath.Replace('\\', '/');
            if (byAssetPath.TryGetValue(normalized, out var byPathHit))
                return byPathHit;
        }

        // Forbid ambiguous name-only fallback when multiple project shaders share ShaderName.
        return byName.TryGetValue(sidecar.ShaderName, out var byNameHits) && byNameHits.Count == 1
            ? byNameHits[0]
            : null;
    }
}
