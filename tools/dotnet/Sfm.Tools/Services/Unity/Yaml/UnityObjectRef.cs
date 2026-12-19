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

    public static IReadOnlyList<UnityObjectRefPathMatch> FindAllWithPaths(
        YamlNode root,
        IReadOnlySet<string>? skipKeys = null)
    {
        var results = new List<UnityObjectRefPathMatch>();
        var keyStack = new List<string>(8);
        // Push (Node, KeyToPush, PopMarker): when PopMarker is true, pop from keyStack.
        var work = new Stack<(YamlNode? Node, string? Key, bool Pop)>();
        work.Push((root, null, false));

        while (work.Count > 0)
        {
            var (node, key, pop) = work.Pop();
            if (pop)
            {
                keyStack.RemoveAt(keyStack.Count - 1);
                continue;
            }

            if (key is not null)
            {
                keyStack.Add(key);
                work.Push((null, null, true));
            }

            switch (node)
            {
                case YamlMappingNode mapping:
                    if (TryRead(mapping, out var reference))
                    {
                        var start = Math.Max(0, keyStack.Count - 3);
                        var path = keyStack.Count == 0
                            ? string.Empty
                            : string.Join('.', keyStack.GetRange(start, keyStack.Count - start));
                        results.Add(new UnityObjectRefPathMatch(path, reference));
                        continue;
                    }

                    var entries = new List<(string? ChildKey, YamlNode Value)>(mapping.Children.Count);
                    foreach (var (keyNode, valueNode) in mapping.Children)
                    {
                        if (keyNode is YamlScalarNode { Value: { } childKey })
                        {
                            if (skipKeys is not null && skipKeys.Contains(childKey))
                                continue;
                            entries.Add((childKey, valueNode));
                        }
                        else
                        {
                            entries.Add((null, valueNode));
                        }
                    }

                    for (var i = entries.Count - 1; i >= 0; i--)
                        work.Push((entries[i].Value, entries[i].ChildKey, false));
                    break;

                case YamlSequenceNode sequence:
                    for (var i = sequence.Children.Count - 1; i >= 0; i--)
                        work.Push((sequence.Children[i], null, false));
                    break;
            }
        }

        return results;
    }
}

public readonly record struct UnityObjectRefMatch(YamlMappingNode Node, UnityObjectRef Reference);

public readonly record struct UnityObjectRefPathMatch(string FieldPath, UnityObjectRef Reference);
