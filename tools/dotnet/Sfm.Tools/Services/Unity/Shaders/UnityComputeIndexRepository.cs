using Microsoft.Data.Sqlite;

namespace Sfm.Tools.Services.Unity.Shaders;

public sealed record UnityComputeDbRecord(
    string Name,
    string? Guid,
    string AssetPath,
    bool IsDuplicateName = false);

internal static class UnityComputeIndexRepository
{
    public static List<UnityComputeDbRecord> QueryComputeRecords(string dbPath)
    {
        using var con = new SqliteConnection($"Data Source={dbPath};Mode=ReadOnly");
        con.Open();

        var raw = new List<(string Name, string? Guid, string AssetPath)>();
        using (var cmd = con.CreateCommand())
        {
            cmd.CommandText = "SELECT name, guid, asset_path FROM compute_shaders ORDER BY name, asset_path";
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
            {
                var name = reader.GetString(0);
                var guid = reader.IsDBNull(1) ? null : reader.GetString(1);
                var assetPath = reader.GetString(2);
                raw.Add((name, guid, assetPath));
            }
        }

        var nameCounts = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var r in raw)
            nameCounts[r.Name] = nameCounts.TryGetValue(r.Name, out var c) ? c + 1 : 1;

        return raw
            .Select(r => new UnityComputeDbRecord(r.Name, r.Guid, r.AssetPath, nameCounts[r.Name] > 1))
            .ToList();
    }
}
