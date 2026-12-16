using System.Globalization;
using System.Text.RegularExpressions;
using YamlDotNet.Core;
using YamlDotNet.Core.Events;
using YamlDotNet.RepresentationModel;

namespace Sfm.Tools.Services.Unity.Yaml;

internal readonly record struct UnityYamlDocumentHeader(
    string RawLine,
    int? ClassId,
    long? FileId,
    bool IsStripped,
    string? ExtraTokens);

internal static partial class UnityYamlParser
{
    [GeneratedRegex(@"^---[ \t]+!u!(\d+)[ \t]+&(-?\d+)(?:[ \t]+(.*?))?[ \t]*$")]
    private static partial Regex UnityDocHeaderRegex();

    public static bool TryParseDocumentHeader(string line, out UnityYamlDocumentHeader header)
    {
        var match = UnityDocHeaderRegex().Match(line);
        if (!match.Success)
        {
            header = default;
            return false;
        }

        if (!int.TryParse(match.Groups[1].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var classId) ||
            !long.TryParse(match.Groups[2].Value, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var fileId))
        {
            header = default;
            return false;
        }

        var tail = match.Groups[3].Success ? match.Groups[3].Value.Trim() : string.Empty;
        var isStripped = false;
        string? extras = null;

        if (tail.Length > 0)
        {
            var parts = tail.Split([' ', '\t'], StringSplitOptions.RemoveEmptyEntries);
            List<string>? extraList = null;
            foreach (var part in parts)
            {
                if (part.Equals("stripped", StringComparison.Ordinal))
                {
                    isStripped = true;
                }
                else
                {
                    extraList ??= [];
                    extraList.Add(part);
                }
            }

            if (extraList is not null)
                extras = string.Join(' ', extraList);
        }

        header = new UnityYamlDocumentHeader(line, classId, fileId, isStripped, extras);
        return true;
    }

    public static string FormatDocumentHeader(int classId, long fileId, bool isStripped, string? extraTokens = null)
    {
        var header = FormattableString.Invariant($"--- !u!{classId} &{fileId}");
        if (isStripped)
            header += " stripped";
        if (!string.IsNullOrWhiteSpace(extraTokens))
            header += " " + extraTokens.Trim();
        return header;
    }

    /// <summary>
    /// Parses a single Unity YAML document body (without its <c>--- !u!...</c> header) into a
    /// <see cref="YamlMappingNode"/>, preserving node styles and tolerating duplicate mapping keys.
    /// </summary>
    public static YamlMappingNode ParseBody(string rawBody)
    {
        if (string.IsNullOrWhiteSpace(rawBody))
            return new YamlMappingNode();

        var parser = new Parser(new StringReader(rawBody));
        if (!parser.TryConsume<StreamStart>(out _))
            return new YamlMappingNode();

        if (parser.Accept<StreamEnd>(out _))
            return new YamlMappingNode();

        if (!parser.TryConsume<DocumentStart>(out _))
            return new YamlMappingNode();

        if (parser.Accept<DocumentEnd>(out _) || parser.Accept<StreamEnd>(out _))
            return new YamlMappingNode();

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
            return CreateScalarNode(scalar);

        if (parser.TryConsume<AnchorAlias>(out var alias))
            return new YamlScalarNode($"*{alias.Value}") { Style = ScalarStyle.Plain };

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
            var value = ReadNode(parser);

            // Unity YAML occasionally contains duplicate keys in legacy/exported assets; last value wins.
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

    private static YamlScalarNode CreateScalarNode(Scalar scalar)
    {
        return new YamlScalarNode(scalar.Value)
        {
            Style = scalar.Style,
            Anchor = scalar.Anchor,
            Tag = scalar.Tag,
        };
    }
}
