using System.Globalization;
using Microsoft.Extensions.Logging;
using Sfm.Tools.Services.Unity.Yaml;
using YamlDotNet.Core;
using YamlDotNet.RepresentationModel;

namespace Sfm.Tools.Commands.Unity;

internal sealed record UnitySerializeRefFixOptions(string ProjectDir, bool DryRun);

internal sealed record UnitySerializeRefFixResult(
    string ProjectDir,
    bool DryRun,
    int FilesScanned,
    int FilesModified,
    int BlocksConverted,
    int EmptyRefIdsRemoved,
    int EntriesConverted);

internal sealed record SerializeRefConvertStats(
    string Content,
    bool Changed,
    int BlocksConverted,
    int EmptyRefIdsRemoved,
    int EntriesConverted);

internal sealed class UnitySerializeRefFixService(ILogger<UnitySerializeRefFixService> logger)
{
    private readonly ILogger<UnitySerializeRefFixService> _logger = logger;

    public UnitySerializeRefFixResult Fix(UnitySerializeRefFixOptions options)
    {
        var projectDir = Path.GetFullPath(options.ProjectDir);
        var assetsDir = Path.Combine(projectDir, "Assets");
        if (!Directory.Exists(assetsDir))
            throw new DirectoryNotFoundException($"Unity project Assets directory not found: '{assetsDir}'.");

        var filesScanned = 0;
        var filesModified = 0;
        var blocksConverted = 0;
        var emptyRemoved = 0;
        var entriesConverted = 0;

        foreach (var fullPath in UnityYamlFileTools.EnumerateYamlFiles(
                     assetsDir, UnityYamlFileTools.SerializeRefExtensions))
        {
            if (UnityYamlFileTools.IsSkippableNonScriptAsset(fullPath))
                continue;

            filesScanned++;
            if (!UnityYamlFile.TryLoad(fullPath, out var yaml) || yaml is null)
                continue;

            var stats = ConvertSerializeReferences(yaml);
            if (!stats.Changed)
                continue;

            filesModified++;
            blocksConverted += stats.BlocksConverted;
            emptyRemoved += stats.EmptyRefIdsRemoved;
            entriesConverted += stats.EntriesConverted;

            if (!options.DryRun)
                UnityYamlFileTools.WriteFileSafely(projectDir, fullPath, yaml.ToYamlString());
        }

        _logger.LogInformation(
            "Unity fix-serialize-refs ({Mode}) on '{Project}': scanned={Scanned}, modified={Modified}, blocks={Blocks}, entries={Entries}, emptyRemoved={Empty}",
            options.DryRun ? "dry-run" : "apply",
            projectDir,
            filesScanned,
            filesModified,
            blocksConverted,
            entriesConverted,
            emptyRemoved);

        return new UnitySerializeRefFixResult(
            ProjectDir: projectDir,
            DryRun: options.DryRun,
            FilesScanned: filesScanned,
            FilesModified: filesModified,
            BlocksConverted: blocksConverted,
            EmptyRefIdsRemoved: emptyRemoved,
            EntriesConverted: entriesConverted);
    }

    public static SerializeRefConvertStats ConvertSerializeReferencesYaml(string text)
    {
        var yaml = UnityYamlFile.Parse(text);
        var (changed, blocksConverted, emptyRemoved, entriesConverted) = ConvertSerializeReferences(yaml);
        if (!changed)
            return new SerializeRefConvertStats(text, false, 0, 0, 0);

        return new SerializeRefConvertStats(
            yaml.ToYamlString(),
            true,
            blocksConverted,
            emptyRemoved,
            entriesConverted);
    }

    private static (bool Changed, int BlocksConverted, int EmptyRefIdsRemoved, int EntriesConverted)
        ConvertSerializeReferences(UnityYamlFile yaml)
    {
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

        return (changed, blocksConverted, emptyRemoved, entriesConverted);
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
