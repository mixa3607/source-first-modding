using System.Buffers;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace Sfm.Tools.Services.Unity.Shaders;

public sealed record UnityShaderDbRecord(
    string Name,
    string JsonPath,
    string Fallback,
    string? Guid,
    string? AssetPath);

internal static class UnityShaderHash
{
    private static readonly string[] ContentProperties =
    [
        "m_ParsedForm",
        "m_Platforms",
        "m_Offsets",
        "m_CompressedLengths",
        "m_DecompressedLengths",
        "m_CompressedBlob",
        "m_StageCounts",
    ];

    public static string ComputeSourceSha256(JsonElement shaderRoot)
    {
        var buffer = new ArrayBufferWriter<byte>(4096);
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            foreach (var prop in ContentProperties)
            {
                if (shaderRoot.TryGetProperty(prop, out var value))
                {
                    writer.WritePropertyName(prop);
                    value.WriteTo(writer);
                }
            }

            writer.WriteEndObject();
        }

        return Convert.ToHexStringLower(SHA256.HashData(buffer.WrittenSpan));
    }

    public static string ComputeSourceSha256FromFile(string fullJsonPath)
    {
        using var stream = File.OpenRead(fullJsonPath);
        using var doc = JsonDocument.Parse(stream);
        return ComputeSourceSha256(doc.RootElement);
    }

    public static List<UnityShaderDbRecord> QueryShaderRecords(string dbPath)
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
        cmd.CommandText = "SELECT name, json_path, fallback_name FROM shaders GROUP BY name ORDER BY name";

        var rows = new List<UnityShaderDbRecord>();
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            var name = reader.GetString(0);
            var jsonPath = reader.GetString(1);
            var fallback = reader.IsDBNull(2) ? "" : reader.GetString(2);

            var expectedAssetPath = InferAssetPathFromJsonPath(jsonPath);
            string? guid = null;
            string? assetPath = null;
            if (expectedAssetPath is not null && assetGuidByPath.TryGetValue(expectedAssetPath, out var match))
            {
                guid = match.Guid;
                assetPath = match.AssetPath;
            }
            else if (expectedAssetPath is not null)
            {
                assetPath = expectedAssetPath;
            }

            rows.Add(new UnityShaderDbRecord(name, jsonPath, fallback, guid, assetPath));
        }

        return rows;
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
