using System.Buffers.Binary;
using System.Text;
using System.Text.Json;

namespace Sfm.Common.Services.Addressables;

public readonly record struct AddressablesCatalogEntry(
    int InternalIdIndex,
    int ProviderIndex,
    int DependencyKeyIndex,
    int PrimaryKeyIndex);

public sealed record AddressablesCatalogData(
    string[] InternalIds,
    string[] ProviderIds,
    List<(object Key, int[] Entries)> Buckets,
    List<AddressablesCatalogEntry> Entries,
    Dictionary<int, List<object>> KeysByEntryIndex)
{
    public const string BundledAssetProviderId =
        "UnityEngine.ResourceManagement.ResourceProviders.BundledAssetProvider";
    public const string SceneProviderId =
        "UnityEngine.ResourceManagement.ResourceProviders.SceneProvider";

    public static string StripSubAsset(string internalId)
    {
        var bracket = internalId.LastIndexOf('[');
        return bracket > 0 && internalId.EndsWith(']') ? internalId[..bracket] : internalId;
    }

    public static bool IsValidGuidHex(ReadOnlySpan<char> value)
    {
        if (value.Length != 32)
            return false;

        foreach (var ch in value)
        {
            if (!Uri.IsHexDigit(ch))
                return false;
        }

        return true;
    }

    public IEnumerable<(int Index, AddressablesCatalogEntry Entry, string RawInternalId, string BaseId)> EnumerateAssetEntries()
    {
        for (var idx = 0; idx < Entries.Count; idx++)
        {
            var entry = Entries[idx];
            if (entry.InternalIdIndex < 0 || entry.InternalIdIndex >= InternalIds.Length)
                continue;

            var provider = entry.ProviderIndex >= 0 && entry.ProviderIndex < ProviderIds.Length
                ? ProviderIds[entry.ProviderIndex]
                : "";
            if (!string.Equals(provider, BundledAssetProviderId, StringComparison.Ordinal) &&
                !string.Equals(provider, SceneProviderId, StringComparison.Ordinal))
            {
                continue;
            }

            var rawInternalId = InternalIds[entry.InternalIdIndex];
            var baseId = StripSubAsset(rawInternalId);
            if (!baseId.StartsWith("Assets/", StringComparison.OrdinalIgnoreCase))
                continue;

            yield return (idx, entry, rawInternalId, baseId);
        }
    }

    public string? ResolveBundleId(int depKeyIndex)
    {
        if (depKeyIndex < 0 || depKeyIndex >= Buckets.Count)
            return null;

        var depEntries = Buckets[depKeyIndex].Entries;
        if (depEntries.Length == 0)
            return null;

        var entryIndex = depEntries[0];
        if (entryIndex < 0 || entryIndex >= Entries.Count)
            return null;

        var internalIdIndex = Entries[entryIndex].InternalIdIndex;
        if (internalIdIndex < 0 || internalIdIndex >= InternalIds.Length)
            return null;

        return InternalIds[internalIdIndex];
    }

    public string ResolveGroupName(int depKeyIndex)
    {
        var bundleId = ResolveBundleId(depKeyIndex);
        if (string.IsNullOrEmpty(bundleId))
            return "Default Local Group";

        var markerIdx = -1;
        foreach (var marker in new[] { "_assets_", "_scenes_" })
        {
            var idx = bundleId.IndexOf(marker, StringComparison.Ordinal);
            if (idx > 0 && (markerIdx < 0 || idx < markerIdx))
                markerIdx = idx;
        }

        var prefix = markerIdx > 0 ? bundleId[..markerIdx] : Path.GetFileNameWithoutExtension(bundleId);
        var sepIdx = prefix.LastIndexOfAny(['\\', '/']);
        return sepIdx >= 0 ? prefix[(sepIdx + 1)..] : prefix;
    }
}

public sealed class AddressablesCatalogReader
{
    public AddressablesCatalogData Read(string catalogPath)
    {
        using var doc = JsonDocument.Parse(File.ReadAllText(catalogPath, Encoding.UTF8));
        var root = doc.RootElement;

        var prefixes = ReadStringArray(root, "m_InternalIdPrefixes");
        var internalIds = ReadStringArray(root, "m_InternalIds")
            .Select(id => ExpandInternalIdPrefix(id, prefixes))
            .ToArray();
        var providerIds = ReadStringArray(root, "m_ProviderIds");

        var keyData = Convert.FromBase64String(root.GetProperty("m_KeyDataString").GetString() ?? "");
        var bucketData = Convert.FromBase64String(root.GetProperty("m_BucketDataString").GetString() ?? "");
        var entryData = Convert.FromBase64String(root.GetProperty("m_EntryDataString").GetString() ?? "");

        var buckets = DecodeBuckets(bucketData, keyData);
        var entries = DecodeEntries(entryData);

        var keysByEntryIndex = new Dictionary<int, List<object>>();
        foreach (var (keyVal, entryIndices) in buckets)
        {
            foreach (var entryIdx in entryIndices)
            {
                if (!keysByEntryIndex.TryGetValue(entryIdx, out var list))
                {
                    list = [];
                    keysByEntryIndex[entryIdx] = list;
                }

                list.Add(keyVal);
            }
        }

        return new AddressablesCatalogData(internalIds, providerIds, buckets, entries, keysByEntryIndex);
    }

    private static string ExpandInternalIdPrefix(string id, string[] prefixes)
    {
        if (prefixes.Length == 0)
            return id;

        var hashIdx = id.IndexOf('#');
        if (hashIdx > 0 && int.TryParse(id.AsSpan(0, hashIdx), out var prefixIdx) &&
            prefixIdx >= 0 && prefixIdx < prefixes.Length)
        {
            return prefixes[prefixIdx] + id[(hashIdx + 1)..];
        }

        return id;
    }

    private static string[] ReadStringArray(JsonElement root, string propName)
    {
        if (!root.TryGetProperty(propName, out var arr) || arr.ValueKind != JsonValueKind.Array)
            return [];

        var result = new string[arr.GetArrayLength()];
        var i = 0;
        foreach (var item in arr.EnumerateArray())
            result[i++] = item.GetString() ?? "";
        return result;
    }

    private static List<(object Key, int[] Entries)> DecodeBuckets(byte[] bucketData, byte[] keyData)
    {
        var count = BinaryPrimitives.ReadInt32LittleEndian(bucketData.AsSpan(0, 4));
        var pos = 4;
        var buckets = new List<(object Key, int[] Entries)>(count);

        for (var i = 0; i < count; i++)
        {
            var dataOffset = BinaryPrimitives.ReadInt32LittleEndian(bucketData.AsSpan(pos, 4));
            var entryCount = BinaryPrimitives.ReadInt32LittleEndian(bucketData.AsSpan(pos + 4, 4));
            pos += 8;

            var entries = new int[entryCount];
            for (var e = 0; e < entryCount; e++)
            {
                entries[e] = BinaryPrimitives.ReadInt32LittleEndian(bucketData.AsSpan(pos, 4));
                pos += 4;
            }

            buckets.Add((ReadSerializedObject(keyData, dataOffset), entries));
        }

        return buckets;
    }

    private static object ReadSerializedObject(byte[] data, int offset)
    {
        var typeCode = data[offset++];
        return typeCode switch
        {
            0 => Encoding.ASCII.GetString(data, offset + 4, BinaryPrimitives.ReadInt32LittleEndian(data.AsSpan(offset, 4))),
            1 => Encoding.Unicode.GetString(data, offset + 4, BinaryPrimitives.ReadInt32LittleEndian(data.AsSpan(offset, 4))),
            2 => BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(offset, 2)),
            3 => BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(offset, 4)),
            4 => BinaryPrimitives.ReadInt32LittleEndian(data.AsSpan(offset, 4)),
            5 or 6 => Encoding.ASCII.GetString(data, offset + 1, data[offset]),
            7 => ReadJsonObject(data, offset),
            _ => throw new InvalidDataException($"Unsupported Addressables key object type {typeCode} at offset {offset - 1}."),
        };
    }

    private static string ReadJsonObject(byte[] data, int offset)
    {
        var assemblyLen = data[offset++];
        offset += assemblyLen;
        var classLen = data[offset++];
        offset += classLen;
        var jsonLen = BinaryPrimitives.ReadInt32LittleEndian(data.AsSpan(offset, 4));
        offset += 4;
        return Encoding.Unicode.GetString(data, offset, jsonLen);
    }

    private static List<AddressablesCatalogEntry> DecodeEntries(byte[] entryData)
    {
        var count = BinaryPrimitives.ReadInt32LittleEndian(entryData.AsSpan(0, 4));
        var entries = new List<AddressablesCatalogEntry>(count);
        var pos = 4;

        for (var i = 0; i < count; i++)
        {
            var internalId = BinaryPrimitives.ReadInt32LittleEndian(entryData.AsSpan(pos, 4));
            var provider = BinaryPrimitives.ReadInt32LittleEndian(entryData.AsSpan(pos + 4, 4));
            var depKey = BinaryPrimitives.ReadInt32LittleEndian(entryData.AsSpan(pos + 8, 4));
            var primaryKey = BinaryPrimitives.ReadInt32LittleEndian(entryData.AsSpan(pos + 20, 4));
            pos += 28;
            entries.Add(new AddressablesCatalogEntry(internalId, provider, depKey, primaryKey));
        }

        return entries;
    }
}
