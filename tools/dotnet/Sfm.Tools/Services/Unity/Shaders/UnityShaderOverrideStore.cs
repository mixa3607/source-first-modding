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
    List<string> DummyShaderNames);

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
        var dbByName = UnityShaderIndexRepository.QueryShaderRecords(unityDbPath)
            .ToDictionary(r => r.Name, StringComparer.Ordinal);

        var results = new List<ShaderOverrideInspection>(entries.Count);
        foreach (var entry in entries)
        {
            if (!dbByName.TryGetValue(entry.Sidecar.ShaderName, out var dbRec))
            {
                results.Add(new ShaderOverrideInspection(entry, ShaderOverrideStatus.MissingUpstream, null));
                continue;
            }

            var fullJsonPath = Path.Combine(primaryRoot, dbRec.JsonPath);
            if (!File.Exists(fullJsonPath))
            {
                results.Add(new ShaderOverrideInspection(entry, ShaderOverrideStatus.MissingDump, dbRec, fullJsonPath));
                continue;
            }

            var currentSha = UnityShaderHash.ComputeSourceSha256FromFile(fullJsonPath);
            var status = string.Equals(currentSha, entry.Sidecar.SourceSha256, StringComparison.OrdinalIgnoreCase)
                ? ShaderOverrideStatus.Valid
                : ShaderOverrideStatus.Stale;
            results.Add(new ShaderOverrideInspection(entry, status, dbRec));
        }

        return results;
    }

    public ProjectShaderScanResult ScanProjectShaders(string projectDir, string? overridesDir = null)
    {
        var fullProjectDir = Path.GetFullPath(projectDir);
        var assetsDir = Path.Combine(fullProjectDir, "Assets");
        var staleDir = string.IsNullOrWhiteSpace(overridesDir) ? null : ResolveStaleDir(overridesDir);
        if (!Directory.Exists(assetsDir))
            return new ProjectShaderScanResult(fullProjectDir, staleDir, [], []);

        var shaders = new List<ProjectShaderInfo>();
        var dummyNames = new HashSet<string>(StringComparer.Ordinal);

        foreach (var file in Directory.EnumerateFiles(assetsDir, "*.shader", SearchOption.AllDirectories)
                     .OrderBy(p => p, StringComparer.Ordinal))
        {
            var rel = PathSafety.GetRelativeUnixPath(fullProjectDir, file);
            var guid = UnityMetaFileHelper.TryReadGuid(file + ".meta");
            if (!UnityAssetIndexer.TryInspectShader(file, out var shaderName, out var isDummy))
                continue;

            shaders.Add(new ProjectShaderInfo(shaderName, rel, file, guid, isDummy));
            if (isDummy)
                dummyNames.Add(shaderName);
        }

        return new ProjectShaderScanResult(
            fullProjectDir,
            staleDir,
            shaders,
            dummyNames.OrderBy(n => n, StringComparer.Ordinal).ToList());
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
        var byName = new Dictionary<string, string>(StringComparer.Ordinal);

        foreach (var file in Directory.EnumerateFiles(assetsDir, "*.shader", SearchOption.AllDirectories)
                     .OrderBy(p => p, StringComparer.Ordinal))
        {
            var rel = PathSafety.GetRelativeUnixPath(fullProjectDir, file);
            byAssetPath.TryAdd(rel, file);

            if (UnityMetaFileHelper.TryReadGuid(file + ".meta") is { } guid)
                byGuid.TryAdd(guid, file);

            if (UnityAssetIndexer.TryInspectShader(file, out var shaderName, out _))
                byName.TryAdd(shaderName, file);
        }

        var overlaid = new List<string>();
        var unmatched = new List<string>();

        foreach (var entry in entries)
        {
            var target = ResolveTargetShaderFile(entry.Sidecar, byGuid, byAssetPath, byName);
            if (target is null || !PathSafety.IsWithinRoot(assetsDir, target))
            {
                unmatched.Add(entry.Sidecar.ShaderName);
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
        var problems = new List<string>();
        foreach (var inspection in InspectOverrides(entries, unityDbPath, primaryRoot))
        {
            var name = inspection.Entry.Sidecar.ShaderName;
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
        IReadOnlyDictionary<string, string> byName)
    {
        if (!string.IsNullOrWhiteSpace(sidecar.Guid) && byGuid.TryGetValue(sidecar.Guid, out var byGuidHit))
            return byGuidHit;

        if (!string.IsNullOrWhiteSpace(sidecar.AssetPath))
        {
            var normalized = sidecar.AssetPath.Replace('\\', '/');
            if (byAssetPath.TryGetValue(normalized, out var byPathHit))
                return byPathHit;
        }

        return byName.TryGetValue(sidecar.ShaderName, out var byNameHit) ? byNameHit : null;
    }
}
