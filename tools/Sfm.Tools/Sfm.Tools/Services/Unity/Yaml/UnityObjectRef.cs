using System.Globalization;
using YamlDotNet.Core.Events;
using YamlDotNet.RepresentationModel;

namespace Sfm.Tools.Services.Unity.Yaml;

/// <summary>
/// Represents a Unity inline object reference such as <c>{fileID: 11500000, guid: ..., type: 3}</c>
/// or a local reference <c>{fileID: 0}</c>.
/// </summary>
public readonly record struct UnityObjectRef(long FileId, string? Guid = null, int? Type = null)
{
    public bool HasGuid => !string.IsNullOrEmpty(Guid);

    public bool IsNull => FileId == 0 && string.IsNullOrEmpty(Guid);

    public static bool TryRead(YamlNode? node, out UnityObjectRef reference)
    {
        reference = default;
        if (node is not YamlMappingNode mapping)
            return false;

        var count = mapping.Children.Count;
        if (count is < 1 or > 3)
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

        if (fileId is null)
            return false;

        if ((guid is null) != (type is null))
            return false;

        reference = new UnityObjectRef(fileId.Value, guid, type);
        return true;
    }

    public YamlMappingNode ToYamlNode()
    {
        var mapping = new YamlMappingNode
        {
            Style = MappingStyle.Flow,
        };
        WriteTo(mapping);
        return mapping;
    }

    public void WriteTo(YamlMappingNode mapping)
    {
        ArgumentNullException.ThrowIfNull(mapping);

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

    /// <summary>
    /// Walks <paramref name="root"/> and yields every mapping that matches a Unity object reference,
    /// along with its enclosing property name (when nested directly under a mapping key).
    /// </summary>
    public static IEnumerable<UnityObjectRefMatch> FindAll(YamlNode root)
    {
        ArgumentNullException.ThrowIfNull(root);

        var stack = new Stack<(YamlNode Node, string? PropertyName)>();
        stack.Push((root, null));

        while (stack.Count > 0)
        {
            var (current, propertyName) = stack.Pop();
            switch (current)
            {
                case YamlMappingNode mapping:
                    if (TryRead(mapping, out var reference))
                    {
                        yield return new UnityObjectRefMatch(mapping, reference, propertyName);
                        continue;
                    }

                    // Collect then push in reverse so yielded order matches document order in O(N).
                    var entries = new List<KeyValuePair<YamlNode, YamlNode>>(mapping.Children.Count);
                    foreach (var kvp in mapping.Children)
                        entries.Add(kvp);

                    for (var i = entries.Count - 1; i >= 0; i--)
                    {
                        var kvp = entries[i];
                        var keyName = kvp.Key is YamlScalarNode scalar ? scalar.Value : null;
                        stack.Push((kvp.Value, keyName));
                    }

                    break;

                case YamlSequenceNode sequence:
                    for (var i = sequence.Children.Count - 1; i >= 0; i--)
                        stack.Push((sequence.Children[i], propertyName));
                    break;
            }
        }
    }
}

public readonly record struct UnityObjectRefMatch(
    YamlMappingNode Node,
    UnityObjectRef Reference,
    string? PropertyName);
