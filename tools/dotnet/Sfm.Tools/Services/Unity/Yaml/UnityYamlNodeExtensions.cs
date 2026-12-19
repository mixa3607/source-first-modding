using YamlDotNet.RepresentationModel;

namespace Sfm.Tools.Services.Unity.Yaml;

public static class UnityYamlNodeExtensions
{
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
