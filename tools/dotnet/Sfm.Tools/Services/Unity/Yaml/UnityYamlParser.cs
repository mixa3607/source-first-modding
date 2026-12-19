using System.Globalization;
using System.Text.RegularExpressions;
using YamlDotNet.Core;
using YamlDotNet.Core.Events;
using YamlDotNet.RepresentationModel;

namespace Sfm.Tools.Services.Unity.Yaml;

internal static partial class UnityYamlParser
{
    [GeneratedRegex(@"^---[ \t]+!u!(-?\d+)[ \t]+&(-?\d+)(?:[ \t]+.*)?$")]
    private static partial Regex UnityDocHeaderRegex();

    public static bool TryParseDocumentHeader(string line, out int classId, out long fileId)
    {
        classId = 0;
        fileId = 0;

        var match = UnityDocHeaderRegex().Match(line);
        if (!match.Success)
            return false;

        return int.TryParse(match.Groups[1].ValueSpan, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out classId) &&
               long.TryParse(match.Groups[2].ValueSpan, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out fileId);
    }

    public static YamlMappingNode ParseBody(string rawBody)
    {
        if (string.IsNullOrWhiteSpace(rawBody))
            return new YamlMappingNode();

        var parser = new Parser(new StringReader(rawBody));
        if (!parser.TryConsume<StreamStart>(out _) ||
            parser.Accept<StreamEnd>(out _) ||
            !parser.TryConsume<DocumentStart>(out _) ||
            parser.Accept<DocumentEnd>(out _) ||
            parser.Accept<StreamEnd>(out _))
        {
            return new YamlMappingNode();
        }

        var root = ReadNode(parser);
        parser.TryConsume<DocumentEnd>(out _);

        if (root is YamlMappingNode mapping)
            return mapping;

        if (root is YamlScalarNode { Value: null or "" })
            return new YamlMappingNode();

        throw new YamlException(
            root.Start,
            root.End,
            $"Expected a YAML mapping at document root, but found {root.NodeType}.");
    }

    private static YamlNode ReadNode(IParser parser)
    {
        if (parser.TryConsume<MappingStart>(out var mapStart))
            return ReadMapping(parser, mapStart);

        if (parser.TryConsume<SequenceStart>(out var seqStart))
            return ReadSequence(parser, seqStart);

        if (parser.TryConsume<Scalar>(out var scalar))
        {
            return new YamlScalarNode(scalar.Value)
            {
                Style = scalar.Style,
                Anchor = scalar.Anchor,
                Tag = scalar.Tag,
            };
        }

        if (parser.TryConsume<AnchorAlias>(out var alias))
            return new YamlScalarNode($"*{alias.Value}") { Style = ScalarStyle.SingleQuoted };

        var unexpected = parser.Current;
        throw new YamlException(
            unexpected?.Start ?? Mark.Empty,
            unexpected?.End ?? Mark.Empty,
            $"Unexpected YAML parsing event: {unexpected?.GetType().Name ?? "EOF"}.");
    }

    private static YamlMappingNode ReadMapping(IParser parser, MappingStart start)
    {
        var mapping = new YamlMappingNode
        {
            Style = start.Style,
            Anchor = start.Anchor,
            Tag = start.Tag,
        };

        while (!parser.TryConsume<MappingEnd>(out _))
        {
            var key = ReadNode(parser);
            var value = parser.Accept<MappingEnd>(out _)
                ? new YamlScalarNode(string.Empty)
                : ReadNode(parser);
            // Unity YAML occasionally contains duplicate keys; last value wins.
            mapping.Children[key] = value;
        }

        return mapping;
    }

    private static YamlSequenceNode ReadSequence(IParser parser, SequenceStart start)
    {
        var sequence = new YamlSequenceNode
        {
            Style = start.Style,
            Anchor = start.Anchor,
            Tag = start.Tag,
        };

        while (!parser.TryConsume<SequenceEnd>(out _))
            sequence.Children.Add(ReadNode(parser));

        return sequence;
    }
}
