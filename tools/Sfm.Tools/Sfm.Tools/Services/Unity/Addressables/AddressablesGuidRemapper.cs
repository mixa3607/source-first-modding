using Sfm.Tools.Services.Unity.Yaml;
using YamlDotNet.RepresentationModel;

namespace Sfm.Tools.Services.Unity.Addressables;

/// <summary>
/// Remaps Addressables and Localization string GUID fields (<c>m_AssetGUID</c>, <c>_guid</c>,
/// <c>m_TableCollectionName</c>, <c>m_TableCollectionNameGuidString</c>) inside Unity YAML documents.
/// </summary>
public interface IAddressablesGuidRemapper
{
    int RemapFile(UnityYamlFile yaml, IReadOnlyDictionary<string, string> catalogToNewGuid);
}

internal sealed class AddressablesGuidRemapper : IAddressablesGuidRemapper
{
    public int RemapFile(UnityYamlFile yaml, IReadOnlyDictionary<string, string> catalogToNewGuid)
    {
        ArgumentNullException.ThrowIfNull(yaml);
        ArgumentNullException.ThrowIfNull(catalogToNewGuid);

        var guidsRemapped = 0;

        foreach (var doc in yaml.Documents)
        {
            if (doc.RawBody is null || !ContainsAddressableGuidField(doc.RawBody))
                continue;

            var docChanged = false;
            RemapGuidScalars(doc.Root, catalogToNewGuid, ref docChanged, ref guidsRemapped);
            if (docChanged)
                doc.MarkDirty();
        }

        return guidsRemapped;
    }

    private static bool ContainsAddressableGuidField(string rawBody)
    {
        return rawBody.Contains("m_AssetGUID", StringComparison.Ordinal) ||
               rawBody.Contains("_guid", StringComparison.Ordinal) ||
               rawBody.Contains("m_TableCollectionName", StringComparison.Ordinal);
    }

    private static void RemapGuidScalars(
        YamlNode node,
        IReadOnlyDictionary<string, string> catalogToNewGuid,
        ref bool docChanged,
        ref int guidsRemapped)
    {
        switch (node)
        {
            case YamlMappingNode mapping:
                foreach (var (keyNode, valueNode) in mapping.Children)
                {
                    if (keyNode is YamlScalarNode { Value: { } key } && valueNode is YamlScalarNode { Value: { } val } scalar)
                    {
                        if (key is "m_AssetGUID" or "_guid" or "m_TableCollectionNameGuidString")
                        {
                            if (catalogToNewGuid.TryGetValue(val, out var newGuid))
                            {
                                scalar.Value = newGuid;
                                docChanged = true;
                                guidsRemapped++;
                            }

                            continue;
                        }

                        if (key == "m_TableCollectionName" && val.StartsWith("GUID:", StringComparison.Ordinal))
                        {
                            var oldGuid = val[5..];
                            if (catalogToNewGuid.TryGetValue(oldGuid, out var newGuid))
                            {
                                scalar.Value = "GUID:" + newGuid;
                                docChanged = true;
                                guidsRemapped++;
                            }

                            continue;
                        }
                    }

                    RemapGuidScalars(valueNode, catalogToNewGuid, ref docChanged, ref guidsRemapped);
                }

                break;

            case YamlSequenceNode sequence:
                foreach (var child in sequence.Children)
                    RemapGuidScalars(child, catalogToNewGuid, ref docChanged, ref guidsRemapped);
                break;
        }
    }
}
