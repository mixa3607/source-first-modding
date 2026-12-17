using System.Globalization;
using YamlDotNet.Core;
using YamlDotNet.Core.Events;
using YamlDotNet.RepresentationModel;

namespace Sfm.Tools.Services.Unity.Yaml;

public static class UnityYamlNodeExtensions
{
    public static bool TryGetNode(this YamlMappingNode mapping, string key, out YamlNode? value)
    {
        ArgumentNullException.ThrowIfNull(mapping);
        return mapping.Children.TryGetValue(new YamlScalarNode(key), out value);
    }

    public static bool TryGetMapping(this YamlMappingNode mapping, string key, out YamlMappingNode? value)
    {
        if (mapping.TryGetNode(key, out var node) && node is YamlMappingNode map)
        {
            value = map;
            return true;
        }

        value = null;
        return false;
    }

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

    public static string? GetString(this YamlMappingNode mapping, string key)
    {
        return mapping.TryGetScalar(key, out var scalar) ? scalar?.Value : null;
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

    public static bool TryGetDouble(this YamlMappingNode mapping, string key, out double value)
    {
        if (mapping.TryGetScalar(key, out var scalar) &&
            scalar?.Value is { } raw &&
            double.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out value))
        {
            return true;
        }

        value = 0;
        return false;
    }

    public static bool TryGetBool(this YamlMappingNode mapping, string key, out bool value)
    {
        if (mapping.TryGetScalar(key, out var scalar) && scalar?.Value is { } raw)
        {
            switch (raw)
            {
                case "1" or "true" or "True" or "TRUE":
                    value = true;
                    return true;
                case "0" or "false" or "False" or "FALSE":
                    value = false;
                    return true;
            }
        }

        value = false;
        return false;
    }

    public static bool TryGetObjectRef(this YamlMappingNode mapping, string key, out UnityObjectRef reference)
    {
        if (mapping.TryGetNode(key, out var node) && UnityObjectRef.TryRead(node, out reference))
            return true;

        reference = default;
        return false;
    }

    public static bool TryGetByPath(this YamlMappingNode mapping, out YamlNode? value, params ReadOnlySpan<string> keys)
    {
        ArgumentNullException.ThrowIfNull(mapping);
        if (keys.IsEmpty)
        {
            value = mapping;
            return true;
        }

        YamlNode current = mapping;
        foreach (var key in keys)
        {
            if (current is not YamlMappingNode currentMap || !currentMap.TryGetNode(key, out var next) || next is null)
            {
                value = null;
                return false;
            }

            current = next;
        }

        value = current;
        return true;
    }

    public static void SetNode(this YamlMappingNode mapping, string key, YamlNode value)
    {
        ArgumentNullException.ThrowIfNull(mapping);
        ArgumentNullException.ThrowIfNull(value);
        mapping.Children[new YamlScalarNode(key)] = value;
    }

    public static void SetScalar(
        this YamlMappingNode mapping,
        string key,
        string? value,
        ScalarStyle style = ScalarStyle.Any)
    {
        ArgumentNullException.ThrowIfNull(mapping);
        mapping.Children[new YamlScalarNode(key)] = new YamlScalarNode(value) { Style = style };
    }

    public static void SetInt64(this YamlMappingNode mapping, string key, long value)
    {
        mapping.SetScalar(key, value.ToString(CultureInfo.InvariantCulture), ScalarStyle.Plain);
    }

    public static void SetBoolAsInt(this YamlMappingNode mapping, string key, bool value)
    {
        mapping.SetScalar(key, value ? "1" : "0", ScalarStyle.Plain);
    }

    public static void SetObjectRef(this YamlMappingNode mapping, string key, UnityObjectRef reference)
    {
        ArgumentNullException.ThrowIfNull(mapping);
        if (mapping.TryGetMapping(key, out var existing) && existing is not null)
        {
            reference.WriteTo(existing);
        }
        else
        {
            mapping.Children[new YamlScalarNode(key)] = reference.ToYamlNode();
        }
    }

    public static YamlMappingNode GetOrCreateMapping(
        this YamlMappingNode mapping,
        string key,
        MappingStyle style = MappingStyle.Block)
    {
        ArgumentNullException.ThrowIfNull(mapping);
        if (mapping.TryGetMapping(key, out var existing) && existing is not null)
            return existing;

        var created = new YamlMappingNode { Style = style };
        mapping.Children[new YamlScalarNode(key)] = created;
        return created;
    }

    public static YamlSequenceNode GetOrCreateSequence(
        this YamlMappingNode mapping,
        string key,
        SequenceStyle style = SequenceStyle.Block)
    {
        ArgumentNullException.ThrowIfNull(mapping);
        if (mapping.TryGetSequence(key, out var existing) && existing is not null)
            return existing;

        var created = new YamlSequenceNode { Style = style };
        mapping.Children[new YamlScalarNode(key)] = created;
        return created;
    }

    public static bool RemoveKey(this YamlMappingNode mapping, string key)
    {
        ArgumentNullException.ThrowIfNull(mapping);
        return mapping.Children.Remove(new YamlScalarNode(key));
    }

    /// <summary>
    /// Iteratively walks all mapping entries under <paramref name="root"/> in document order.
    /// Return <see langword="false"/> from <paramref name="visitEntry"/> to skip descending into the entry's value.
    /// </summary>
    public static void VisitMappingEntries(this YamlNode root, Func<YamlNode, YamlNode, bool> visitEntry)
    {
        ArgumentNullException.ThrowIfNull(root);
        ArgumentNullException.ThrowIfNull(visitEntry);

        var stack = new Stack<YamlNode>();
        stack.Push(root);

        while (stack.Count > 0)
        {
            switch (stack.Pop())
            {
                case YamlMappingNode mapping:
                    var children = new List<YamlNode>();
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
