using YamlDotNet.Core;
using YamlDotNet.Core.Events;
using YamlDotNet.RepresentationModel;

namespace Sfm.Tools.Services.Unity.Yaml;

internal static class UnityYamlEmitter
{
    private static readonly EmitterSettings Settings = new(
        bestIndent: 2,
        bestWidth: int.MaxValue,
        isCanonical: false,
        maxSimpleKeyLength: 1024,
        skipAnchorName: false,
        indentSequences: false);

    /// <summary>
    /// Emits a <see cref="YamlNode"/> as Unity-styled YAML text (without <c>---</c> or <c>...</c> markers)
    /// using LF line endings; the caller normalizes line endings to match the enclosing file.
    /// </summary>
    public static string EmitNode(YamlNode root)
    {
        ArgumentNullException.ThrowIfNull(root);

        if (root is YamlMappingNode { Children.Count: 0 })
            return string.Empty;

        using var writer = new StringWriter();
        writer.NewLine = "\n";
        var emitter = new Emitter(writer, Settings);

        emitter.Emit(new StreamStart());
        emitter.Emit(new DocumentStart(version: null, tags: null, isImplicit: true));
        EmitRecursive(emitter, root);
        emitter.Emit(new DocumentEnd(isImplicit: true));
        emitter.Emit(new StreamEnd());

        return writer.ToString().TrimEnd('\r', '\n');
    }

    private static void EmitRecursive(IEmitter emitter, YamlNode node)
    {
        switch (node)
        {
            case YamlMappingNode mapping:
                EmitMapping(emitter, mapping);
                break;

            case YamlSequenceNode sequence:
                EmitSequence(emitter, sequence);
                break;

            case YamlScalarNode scalar:
                EmitScalar(emitter, scalar);
                break;

            default:
                throw new NotSupportedException($"Unsupported YAML node type: '{node.GetType().Name}'.");
        }
    }

    private static void EmitMapping(IEmitter emitter, YamlMappingNode mapping)
    {
        var style = mapping.Children.Count == 0 && mapping.Style == MappingStyle.Any
            ? MappingStyle.Flow
            : mapping.Style;

        emitter.Emit(new MappingStart(
            mapping.Anchor,
            mapping.Tag,
            isImplicit: mapping.Tag.IsEmpty,
            style));

        foreach (var (key, value) in mapping.Children)
        {
            EmitRecursive(emitter, key);
            EmitRecursive(emitter, value);
        }

        emitter.Emit(new MappingEnd());
    }

    private static void EmitSequence(IEmitter emitter, YamlSequenceNode sequence)
    {
        var style = sequence.Children.Count == 0 && sequence.Style == SequenceStyle.Any
            ? SequenceStyle.Flow
            : sequence.Style;

        emitter.Emit(new SequenceStart(
            sequence.Anchor,
            sequence.Tag,
            isImplicit: sequence.Tag.IsEmpty,
            style));

        foreach (var child in sequence.Children)
            EmitRecursive(emitter, child);

        emitter.Emit(new SequenceEnd());
    }

    private static void EmitScalar(IEmitter emitter, YamlScalarNode scalar)
    {
        var value = scalar.Value ?? string.Empty;
        var style = scalar.Style;
        if (style == ScalarStyle.Any && value.Length == 0)
            style = ScalarStyle.Plain;

        var isImplicit = scalar.Tag.IsEmpty;

        emitter.Emit(new Scalar(
            scalar.Anchor,
            scalar.Tag,
            value,
            style,
            isPlainImplicit: isImplicit,
            isQuotedImplicit: isImplicit));
    }
}
