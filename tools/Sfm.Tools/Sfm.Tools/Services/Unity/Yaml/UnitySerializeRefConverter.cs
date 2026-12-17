using System.Globalization;
using YamlDotNet.Core;
using YamlDotNet.RepresentationModel;

namespace Sfm.Tools.Services.Unity.Yaml;

public readonly record struct SerializeRefConvertStats(
    bool Changed,
    int BlocksConverted,
    int EmptyRefIdsRemoved,
    int EntriesConverted);

/// <summary>
/// Converts Unity 2021.2+ <c>RefIds</c>/<c>rid</c> blocks inside <c>references: version: 1</c>
/// YAML documents into Unity 2020.3 native 8-hex-digit keys.
/// </summary>
public interface IUnitySerializeRefConverter
{
    SerializeRefConvertStats Convert(UnityYamlFile yaml);
}

internal sealed class UnitySerializeRefConverter : IUnitySerializeRefConverter
{
    public SerializeRefConvertStats Convert(UnityYamlFile yaml)
    {
        ArgumentNullException.ThrowIfNull(yaml);

        var changed = false;
        var blocksConverted = 0;
        var emptyRemoved = 0;
        var entriesConverted = 0;

        foreach (var doc in yaml.Documents)
        {
            if (doc.RawBody is null || !doc.RawBody.Contains("RefIds:", StringComparison.Ordinal))
                continue;

            var docChanged = false;
            VisitNode(doc.Root, ref docChanged, ref blocksConverted, ref emptyRemoved, ref entriesConverted);
            if (docChanged)
            {
                doc.MarkDirty();
                changed = true;
            }
        }

        return new SerializeRefConvertStats(changed, blocksConverted, emptyRemoved, entriesConverted);
    }

    private static void VisitNode(
        YamlNode node,
        ref bool docChanged,
        ref int blocksConverted,
        ref int emptyRemoved,
        ref int entriesConverted)
    {
        switch (node)
        {
            case YamlMappingNode mapping:
                foreach (var (keyNode, valueNode) in mapping.Children)
                {
                    if (keyNode is YamlScalarNode { Value: "references" } &&
                        valueNode is YamlMappingNode refsMapping &&
                        TryConvertReferencesBlock(
                            refsMapping,
                            ref blocksConverted,
                            ref emptyRemoved,
                            ref entriesConverted))
                    {
                        docChanged = true;
                        continue;
                    }

                    VisitNode(valueNode, ref docChanged, ref blocksConverted, ref emptyRemoved, ref entriesConverted);
                }

                break;

            case YamlSequenceNode sequence:
                foreach (var child in sequence.Children)
                    VisitNode(child, ref docChanged, ref blocksConverted, ref emptyRemoved, ref entriesConverted);
                break;
        }
    }

    private static bool TryConvertReferencesBlock(
        YamlMappingNode refsMapping,
        ref int blocksConverted,
        ref int emptyRemoved,
        ref int entriesConverted)
    {
        if (!refsMapping.TryGetInt32("version", out var version) || version != 1)
            return false;

        if (!refsMapping.TryGetSequence("RefIds", out var refIdsSeq) || refIdsSeq is null)
            return false;

        if (refIdsSeq.Children.Count == 0)
        {
            refsMapping.RemoveKey("RefIds");
            emptyRemoved++;
            return true;
        }

        var convertedEntries = new List<(string HexKey, YamlMappingNode Entry)>(refIdsSeq.Children.Count);
        foreach (var item in refIdsSeq.Children)
        {
            if (item is not YamlMappingNode entryMap || !entryMap.TryGetInt64("rid", out var rid))
                return false;

            var hex = rid is >= int.MinValue and <= uint.MaxValue
                ? unchecked((uint)rid).ToString("x8", CultureInfo.InvariantCulture)
                : unchecked((ulong)rid).ToString("x16", CultureInfo.InvariantCulture);

            var payload = new YamlMappingNode { Style = entryMap.Style };
            foreach (var (k, v) in entryMap.Children)
            {
                if (k is YamlScalarNode { Value: "rid" })
                    continue;
                payload.Children[k] = v;
            }

            convertedEntries.Add((hex, payload));
        }

        refsMapping.RemoveKey("RefIds");
        foreach (var (hexKey, entry) in convertedEntries)
        {
            refsMapping.Children[new YamlScalarNode(hexKey) { Style = ScalarStyle.Plain }] = entry;
            entriesConverted++;
        }

        blocksConverted++;
        return true;
    }
}
