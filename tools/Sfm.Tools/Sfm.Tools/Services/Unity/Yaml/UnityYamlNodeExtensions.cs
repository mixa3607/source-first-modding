using System.Globalization;
using YamlDotNet.RepresentationModel;

namespace Sfm.Tools.Services.Unity.Yaml;

public static class UnityYamlNodeExtensions
{
    public static bool TryGetNode(this YamlMappingNode mapping, string key, out YamlNode? value) =>
        mapping.Children.TryGetValue(new YamlScalarNode(key), out value);

    public static bool TryGetSequence(this YamlMappingNode mapping, string key, out YamlSequenceNode? value)
    {
        if (mapping.TryGetNode(key, out var node) && node is YamlSequenceNode seq)
        {
            value = seq;
            return true;
        }

        value = null;
        return false;
    }

    public static bool TryGetScalar(this YamlMappingNode mapping, string key, out YamlScalarNode? value)
    {
        if (mapping.TryGetNode(key, out var node) && node is YamlScalarNode scalar)
        {
            value = scalar;
            return true;
        }

        value = null;
        return false;
    }

    public static bool TryGetInt64(this YamlMappingNode mapping, string key, out long value)
    {
        if (mapping.TryGetScalar(key, out var scalar) &&
            scalar?.Value is { } raw &&
            long.TryParse(raw, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out value))
        {
            return true;
        }

        value = 0;
        return false;
    }

    public static bool TryGetInt32(this YamlMappingNode mapping, string key, out int value)
    {
        if (mapping.TryGetScalar(key, out var scalar) &&
            scalar?.Value is { } raw &&
            int.TryParse(raw, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out value))
        {
            return true;
        }

        value = 0;
        return false;
    }

    public static bool RemoveKey(this YamlMappingNode mapping, string key) =>
        mapping.Children.Remove(new YamlScalarNode(key));

    public static void VisitMappingEntries(this YamlNode root, Func<YamlNode, YamlNode, bool> visitEntry)
    {
        var stack = new Stack<YamlNode>();
        stack.Push(root);

        while (stack.Count > 0)
        {
            switch (stack.Pop())
            {
                case YamlMappingNode mapping:
                    var children = new List<YamlNode>(mapping.Children.Count);
                    foreach (var (keyNode, valueNode) in mapping.Children)
                    {
                        if (visitEntry(keyNode, valueNode))
                            children.Add(valueNode);
                    }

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
