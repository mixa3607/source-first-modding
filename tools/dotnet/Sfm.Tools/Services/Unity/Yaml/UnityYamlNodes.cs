using System.Globalization;
using YamlDotNet.Core.Events;
using YamlDotNet.RepresentationModel;

namespace Sfm.Tools.Services.Unity.Yaml;

/// <summary>
/// Shared typed accessors and node builders for <see cref="YamlMappingNode"/> trees
/// parsed by <see cref="UnityYamlParser"/>.
/// </summary>
public static class UnityYamlNodes
{
    public static bool TryGetMapping(YamlMappingNode map, string key, out YamlMappingNode? value)
    {
        if (map.Children.TryGetValue(new YamlScalarNode(key), out var node) && node is YamlMappingNode mapping)
        {
            value = mapping;
            return true;
        }

        value = null;
        return false;
    }

    public static bool TryGetSequence(YamlMappingNode map, string key, out YamlSequenceNode? value)
    {
        if (map.Children.TryGetValue(new YamlScalarNode(key), out var node) && node is YamlSequenceNode seq)
        {
            value = seq;
            return true;
        }

        value = null;
        return false;
    }

    public static bool TryGetScalar(YamlMappingNode map, string key, out string? value)
    {
        if (map.Children.TryGetValue(new YamlScalarNode(key), out var node) && node is YamlScalarNode scalar)
        {
            value = scalar.Value;
            return true;
        }

        value = null;
        return false;
    }

    public static bool TryGetInt(YamlMappingNode map, string key, out int value)
    {
        if (TryGetScalar(map, key, out var raw) &&
            int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out value))
        {
            return true;
        }

        value = 0;
        return false;
    }

    public static bool TryGetFloat(YamlMappingNode map, string key, out float value)
    {
        if (TryGetScalar(map, key, out var raw) &&
            float.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed) &&
            float.IsFinite(parsed))
        {
            value = parsed;
            return true;
        }

        value = 0f;
        return false;
    }

    public static YamlMappingNode CreateFlowMapping(params (string Key, string Value)[] entries)
    {
        var map = new YamlMappingNode { Style = MappingStyle.Flow };
        foreach (var (k, v) in entries)
            map.Add(new YamlScalarNode(k), new YamlScalarNode(v));
        return map;
    }
}
