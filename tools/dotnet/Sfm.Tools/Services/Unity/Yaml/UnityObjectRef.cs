using System.Globalization;
using YamlDotNet.Core.Events;
using YamlDotNet.RepresentationModel;

namespace Sfm.Tools.Services.Unity.Yaml;

/// <summary>
/// Unity inline object reference (<c>{fileID: 11500000, guid: ..., type: 3}</c> or <c>{fileID: 0}</c>).
/// </summary>
public readonly record struct UnityObjectRef(long FileId, string? Guid = null, int? Type = null)
{
    public static bool TryRead(YamlNode? node, out UnityObjectRef reference)
    {
        reference = default;
        if (node is not YamlMappingNode mapping || mapping.Children.Count is < 1 or > 3)
            return false;

        long? fileId = null;
        string? guid = null;
        int? type = null;

        foreach (var (keyNode, valueNode) in mapping.Children)
        {
            if (keyNode is not YamlScalarNode { Value: { } key } ||
                valueNode is not YamlScalarNode { Value: { } rawValue })
            {
                return false;
            }

            switch (key)
            {
                case "fileID":
                    if (!long.TryParse(rawValue, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var parsedFileId))
                        return false;
                    fileId = parsedFileId;
                    break;

                case "guid":
                    guid = rawValue;
                    break;

                case "type":
                    if (!int.TryParse(rawValue, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var parsedType))
                        return false;
                    type = parsedType;
                    break;

                default:
                    return false;
            }
        }

        if (fileId is null || (guid is null) != (type is null))
            return false;

        reference = new UnityObjectRef(fileId.Value, guid, type);
        return true;
    }

    public void WriteTo(YamlMappingNode mapping)
    {
        mapping.Style = MappingStyle.Flow;
        mapping.Children.Clear();
        mapping.Add(
            new YamlScalarNode("fileID"),
            new YamlScalarNode(FileId.ToString(CultureInfo.InvariantCulture)));

        if (!string.IsNullOrEmpty(Guid))
        {
            mapping.Add(new YamlScalarNode("guid"), new YamlScalarNode(Guid));
            mapping.Add(
                new YamlScalarNode("type"),
                new YamlScalarNode((Type ?? 0).ToString(CultureInfo.InvariantCulture)));
        }
    }

    public static IEnumerable<UnityObjectRefMatch> FindAll(YamlNode root)
    {
        var results = new List<UnityObjectRefMatch>();
        Walk(root, null, null, (mapping, reference, _) => results.Add(new UnityObjectRefMatch(mapping, reference)));
        return results;
    }

    public static IReadOnlyList<UnityObjectRefPathMatch> FindAllWithPaths(
        YamlNode root,
        IReadOnlySet<string>? skipKeys = null)
    {
        var results = new List<UnityObjectRefPathMatch>();
        var keyStack = new List<string>(8);
        Walk(root, skipKeys, keyStack, (_, reference, keys) =>
        {
            var start = Math.Max(0, keys!.Count - 3);
            var path = keys.Count == 0
                ? string.Empty
                : string.Join('.', keys.GetRange(start, keys.Count - start));
            results.Add(new UnityObjectRefPathMatch(path, reference));
        });
        return results;
    }

    private static void Walk(
        YamlNode node,
        IReadOnlySet<string>? skipKeys,
        List<string>? keyStack,
        Action<YamlMappingNode, UnityObjectRef, List<string>?> onMatch)
    {
        switch (node)
        {
            case YamlMappingNode mapping:
                if (TryRead(mapping, out var reference))
                {
                    onMatch(mapping, reference, keyStack);
                    return;
                }

                foreach (var (keyNode, valueNode) in mapping.Children)
                {
                    var key = (keyNode as YamlScalarNode)?.Value;
                    if (key is not null && skipKeys is not null && skipKeys.Contains(key))
                        continue;

                    if (key is not null && keyStack is not null)
                        keyStack.Add(key);
                    Walk(valueNode, skipKeys, keyStack, onMatch);
                    if (key is not null && keyStack is not null)
                        keyStack.RemoveAt(keyStack.Count - 1);
                }

                break;

            case YamlSequenceNode sequence:
                foreach (var item in sequence.Children)
                    Walk(item, skipKeys, keyStack, onMatch);
                break;
        }
    }
}

public readonly record struct UnityObjectRefMatch(YamlMappingNode Node, UnityObjectRef Reference);

public readonly record struct UnityObjectRefPathMatch(string FieldPath, UnityObjectRef Reference);
