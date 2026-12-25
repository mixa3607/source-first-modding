using System.Text.Json;
using Microsoft.Data.Sqlite;
using Sfm.Tools.Services.Unity.Project;

namespace Sfm.Tools.Services.Unity.Shaders;

public sealed record UnityShaderDbRecord(
    string Name,
    string JsonPath,
    string Fallback,
    string? Guid,
    string? AssetPath,
    bool IsDuplicateName = false);

internal static class UnityShaderIndexRepository
{
    private sealed record RawShaderRow(
        string Name,
        string JsonPath,
        string Fallback,
        string? PropertiesJson);

    private sealed record ProjectShaderCandidate(
        string AssetPath,
        string? Guid,
        List<string> PropList,
        HashSet<string> PropSet);

    public static List<UnityShaderDbRecord> QueryShaderRecords(string dbPath, string? primaryRoot = null)
    {
        using var con = new SqliteConnection($"Data Source={dbPath};Mode=ReadOnly");
        con.Open();

        var assetGuidByPath = new Dictionary<string, (string? Guid, string AssetPath)>(StringComparer.OrdinalIgnoreCase);
        using (var tableCheck = con.CreateCommand())
        {
            tableCheck.CommandText = "SELECT 1 FROM sqlite_master WHERE type = 'table' AND name = 'assets' LIMIT 1";
            if (tableCheck.ExecuteScalar() is not null)
            {
                using var assetCmd = con.CreateCommand();
                assetCmd.CommandText = "SELECT asset_path, guid FROM assets WHERE kind = 'shader'";
                using var assetReader = assetCmd.ExecuteReader();
                while (assetReader.Read())
                {
                    var assetPath = assetReader.GetString(0);
                    var guid = assetReader.IsDBNull(1) ? null : assetReader.GetString(1);
                    assetGuidByPath[assetPath] = (guid, assetPath);
                }
            }
        }

        using var cmd = con.CreateCommand();
        cmd.CommandText = "SELECT name, json_path, fallback_name, properties_json FROM shaders ORDER BY name, id";

        var rawRows = new List<RawShaderRow>();
        using (var reader = cmd.ExecuteReader())
        {
            while (reader.Read())
            {
                var name = reader.GetString(0);
                var jsonPath = reader.GetString(1);
                var fallback = reader.IsDBNull(2) ? "" : reader.GetString(2);
                var propsJson = reader.IsDBNull(3) ? null : reader.GetString(3);
                rawRows.Add(new RawShaderRow(name, jsonPath, fallback, propsJson));
            }
        }

        var resolvedRoot = !string.IsNullOrWhiteSpace(primaryRoot)
            ? Path.GetFullPath(primaryRoot)
            : Path.GetDirectoryName(Path.GetFullPath(dbPath)) ?? Directory.GetCurrentDirectory();
        var exportedProjectRoot = Path.Combine(resolvedRoot, "unity-project", "ExportedProject");
        var hasExportedProject = Directory.Exists(exportedProjectRoot);

        // Lazily inspect ExportedProject/*.shader files ONLY when duplicate ShaderLab names exist.
        Dictionary<string, List<ProjectShaderCandidate>>? projectShadersByName = null;

        var results = new List<UnityShaderDbRecord>(rawRows.Count);
        foreach (var group in rawRows.GroupBy(r => r.Name, StringComparer.Ordinal))
        {
            var groupRows = group.ToList();
            if (groupRows.Count == 1)
            {
                var row = groupRows[0];
                var (guid, assetPath) = MatchByInferredPath(row.JsonPath, assetGuidByPath);
                results.Add(new UnityShaderDbRecord(row.Name, row.JsonPath, row.Fallback, guid, assetPath, IsDuplicateName: false));
                continue;
            }

            if (hasExportedProject && projectShadersByName is null)
                projectShadersByName = ScanExportedProjectShaders(exportedProjectRoot, assetGuidByPath);

            if (projectShadersByName is not null &&
                projectShadersByName.TryGetValue(group.Key, out var candidates) &&
                candidates.Count > 0)
            {
                results.AddRange(CorrelateDuplicateGroup(groupRows, candidates, resolvedRoot, assetGuidByPath));
            }
            else
            {
                foreach (var row in groupRows)
                {
                    var (guid, assetPath) = MatchByInferredPath(row.JsonPath, assetGuidByPath);
                    results.Add(new UnityShaderDbRecord(row.Name, row.JsonPath, row.Fallback, guid, assetPath, IsDuplicateName: true));
                }
            }
        }

        return results;
    }

    private static List<UnityShaderDbRecord> CorrelateDuplicateGroup(
        List<RawShaderRow> groupRows,
        List<ProjectShaderCandidate> candidates,
        string primaryRoot,
        Dictionary<string, (string? Guid, string AssetPath)> assetGuidByPath)
    {
        var rowProps = groupRows
            .Select(r => ExtractDbPropertyNames(r.PropertiesJson, primaryRoot, r.JsonPath))
            .ToList();

        // Build all (rowIdx, candIdx, score) pairs and greedily match highest-scoring first.
        var pairs = new List<(int RowIdx, int CandIdx, double Score)>(groupRows.Count * candidates.Count);
        for (var ri = 0; ri < groupRows.Count; ri++)
        {
            var rList = rowProps[ri];
            var rSet = new HashSet<string>(rList, StringComparer.Ordinal);
            var inferred = InferAssetPathFromJsonPath(groupRows[ri].JsonPath);

            for (var ci = 0; ci < candidates.Count; ci++)
            {
                var cand = candidates[ci];
                double score = 0;
                if (rList.Count > 0 || cand.PropList.Count > 0)
                {
                    if (rList.SequenceEqual(cand.PropList, StringComparer.Ordinal))
                        score += 10_000;
                    else if (rSet.SetEquals(cand.PropSet))
                        score += 5_000;
                    else
                    {
                        var intersect = rSet.Count(p => cand.PropSet.Contains(p));
                        var union = rSet.Count + cand.PropSet.Count - intersect;
                        if (union > 0)
                            score += (intersect * 1_000.0) / union;
                    }
                }

                if (inferred is not null && string.Equals(inferred, cand.AssetPath, StringComparison.OrdinalIgnoreCase))
                    score += 10;

                pairs.Add((ri, ci, score));
            }
        }

        pairs.Sort((a, b) =>
        {
            var cmp = b.Score.CompareTo(a.Score);
            if (cmp != 0) return cmp;
            cmp = a.RowIdx.CompareTo(b.RowIdx);
            return cmp != 0 ? cmp : a.CandIdx.CompareTo(b.CandIdx);
        });

        var assignedCandByRow = new int[groupRows.Count];
        Array.Fill(assignedCandByRow, -1);
        var usedCands = new bool[candidates.Count];

        foreach (var (ri, ci, _) in pairs)
        {
            if (assignedCandByRow[ri] >= 0 || usedCands[ci])
                continue;
            assignedCandByRow[ri] = ci;
            usedCands[ci] = true;
        }

        var claimedPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (var ri = 0; ri < groupRows.Count; ri++)
        {
            if (assignedCandByRow[ri] >= 0)
                claimedPaths.Add(candidates[assignedCandByRow[ri]].AssetPath);
        }

        var output = new List<UnityShaderDbRecord>(groupRows.Count);
        for (var ri = 0; ri < groupRows.Count; ri++)
        {
            var row = groupRows[ri];
            if (assignedCandByRow[ri] >= 0)
            {
                var cand = candidates[assignedCandByRow[ri]];
                output.Add(new UnityShaderDbRecord(row.Name, row.JsonPath, row.Fallback, cand.Guid, cand.AssetPath, IsDuplicateName: true));
            }
            else
            {
                var (guid, assetPath) = MatchByInferredPath(row.JsonPath, assetGuidByPath);
                if (assetPath is not null && claimedPaths.Contains(assetPath))
                {
                    guid = null;
                    assetPath = null;
                }

                output.Add(new UnityShaderDbRecord(row.Name, row.JsonPath, row.Fallback, guid, assetPath, IsDuplicateName: true));
            }
        }

        return output;
    }

    private static Dictionary<string, List<ProjectShaderCandidate>> ScanExportedProjectShaders(
        string exportedProjectRoot,
        Dictionary<string, (string? Guid, string AssetPath)> assetGuidByPath)
    {
        var byName = new Dictionary<string, List<ProjectShaderCandidate>>(StringComparer.Ordinal);
        var assetsDir = Path.Combine(exportedProjectRoot, "Assets");
        if (!Directory.Exists(assetsDir))
            return byName;

        IEnumerable<(string FullPath, string RelPath, string? Guid)> shaderFiles;
        if (assetGuidByPath.Count > 0)
        {
            shaderFiles = assetGuidByPath.Values
                .Where(a => a.AssetPath.EndsWith(".shader", StringComparison.OrdinalIgnoreCase))
                .Select(a => (Path.Combine(exportedProjectRoot, a.AssetPath.Replace('/', Path.DirectorySeparatorChar)), a.AssetPath, a.Guid))
                .Where(x => File.Exists(x.Item1));
        }
        else
        {
            shaderFiles = Directory.EnumerateFiles(assetsDir, "*.shader", SearchOption.AllDirectories)
                .OrderBy(p => p, StringComparer.Ordinal)
                .Select(full =>
                {
                    var rel = Path.GetRelativePath(exportedProjectRoot, full).Replace('\\', '/');
                    var guid = Yaml.UnityMetaFileHelper.TryReadGuid(full + ".meta");
                    return (full, rel, guid);
                });
        }

        foreach (var (fullPath, relPath, guid) in shaderFiles)
        {
            if (!UnityAssetIndexer.TryInspectShader(fullPath, out var shaderName, out _))
                continue;

            var propList = UnityAssetIndexer.ExtractPropertyNames(File.ReadAllText(fullPath));
            var propSet = new HashSet<string>(propList, StringComparer.Ordinal);
            if (!byName.TryGetValue(shaderName, out var list))
            {
                list = [];
                byName[shaderName] = list;
            }

            list.Add(new ProjectShaderCandidate(relPath, guid, propList, propSet));
        }

        return byName;
    }

    private static List<string> ExtractDbPropertyNames(string? propertiesJson, string primaryRoot, string jsonPath)
    {
        var names = new List<string>();
        if (!string.IsNullOrWhiteSpace(propertiesJson))
        {
            try
            {
                using var doc = JsonDocument.Parse(propertiesJson);
                if (doc.RootElement.ValueKind == JsonValueKind.Array)
                {
                    foreach (var elem in doc.RootElement.EnumerateArray())
                    {
                        if (elem.ValueKind == JsonValueKind.Object &&
                            elem.TryGetProperty("m_Name", out var nameEl) &&
                            nameEl.ValueKind == JsonValueKind.String &&
                            nameEl.GetString() is { Length: > 0 } propName)
                        {
                            names.Add(propName);
                        }
                    }
                }
            }
            catch (JsonException)
            {
            }
        }

        if (names.Count > 0)
            return names;

        // Fallback: inspect primary-content JSON directly if properties_json was empty.
        var fullJsonPath = Path.Combine(primaryRoot, jsonPath);
        if (!File.Exists(fullJsonPath))
            return names;

        try
        {
            using var stream = File.OpenRead(fullJsonPath);
            using var doc = JsonDocument.Parse(stream);
            if (doc.RootElement.TryGetProperty("m_ParsedForm", out var pf) &&
                pf.TryGetProperty("m_PropInfo", out var pi) &&
                pi.TryGetProperty("m_Props", out var props) &&
                props.ValueKind == JsonValueKind.Array)
            {
                foreach (var elem in props.EnumerateArray())
                {
                    if (elem.TryGetProperty("m_Name", out var nameEl) &&
                        nameEl.ValueKind == JsonValueKind.String &&
                        nameEl.GetString() is { Length: > 0 } propName)
                    {
                        names.Add(propName);
                    }
                }
            }
        }
        catch (JsonException)
        {
        }

        return names;
    }

    private static (string? Guid, string? AssetPath) MatchByInferredPath(
        string jsonPath,
        Dictionary<string, (string? Guid, string AssetPath)> assetGuidByPath)
    {
        var expectedAssetPath = InferAssetPathFromJsonPath(jsonPath);
        if (expectedAssetPath is not null && assetGuidByPath.TryGetValue(expectedAssetPath, out var match))
            return (match.Guid, match.AssetPath);

        return (null, expectedAssetPath);
    }

    private static string? InferAssetPathFromJsonPath(string jsonPath)
    {
        var normalized = jsonPath.Replace('\\', '/');
        const string prefix = "primary-content/";
        if (normalized.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            normalized = normalized[prefix.Length..];

        if (!normalized.EndsWith(".json", StringComparison.OrdinalIgnoreCase))
            return null;

        return normalized[..^".json".Length] + ".shader";
    }
}
