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
        var stack = new Stack<YamlNode>();
        stack.Push(root);

        while (stack.Count > 0)
        {
            switch (stack.Pop())
            {
                case YamlMappingNode mapping:
                    if (TryRead(mapping, out var reference))
                    {
                        yield return new UnityObjectRefMatch(mapping, reference);
                        continue;
                    }

                    var children = new List<YamlNode>(mapping.Children.Count);
                    foreach (var (_, value) in mapping.Children)
                        children.Add(value);

                    for (var i = children.Count - 1; i >= 0; i--)
                        stack.Push(children[i]);
                    break;

                case YamlSequenceNode sequence:
                    for (var i = sequence.Children.Count - 1; i >= 0; i--)
                        stack.Push(sequence.Children[i]);
                    break;
            }
        }
    }
}

public readonly record struct UnityObjectRefMatch(YamlMappingNode Node, UnityObjectRef Reference);
