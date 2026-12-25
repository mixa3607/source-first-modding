using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using Sfm.Common.Models;

namespace Sfm.ShaderVerifier.Validation.ShaderLab;

internal readonly record struct ParsedStateValue(
    bool IsProperty,
    bool IsUnknown,
    double LiteralValue,
    string? PropertyName,
    string? UnknownText)
{
    public static ParsedStateValue Literal(double value) => new(false, false, value, null, null);

    public static ParsedStateValue Property(string name) => new(true, false, 0, name, null);

    public static ParsedStateValue Unknown(string text) => new(false, true, 0, null, text);
}

internal static class ShaderLabKeywords
{
    internal const double FloatEpsilon = 1e-4;
    private const string NonInitName = "<noninit>";

    internal static readonly Dictionary<string, int> Cull = new(StringComparer.OrdinalIgnoreCase)
    {
        ["Off"] = 0,
        ["Front"] = 1,
        ["Back"] = 2,
    };

    internal static readonly Dictionary<string, int> OnOff = new(StringComparer.OrdinalIgnoreCase)
    {
        ["Off"] = 0,
        ["On"] = 1,
    };

    internal static readonly Dictionary<string, int> Compare = new(StringComparer.OrdinalIgnoreCase)
    {
        ["Off"] = 0,
        ["Disabled"] = 0,
        ["Never"] = 1,
        ["Less"] = 2,
        ["Equal"] = 3,
        ["LEqual"] = 4,
        ["Greater"] = 5,
        ["NotEqual"] = 6,
        ["GEqual"] = 7,
        ["Always"] = 8,
    };

    internal static readonly Dictionary<string, int> BlendFactor = new(StringComparer.OrdinalIgnoreCase)
    {
        ["Zero"] = 0,
        ["One"] = 1,
        ["DstColor"] = 2,
        ["SrcColor"] = 3,
        ["OneMinusDstColor"] = 4,
        ["SrcAlpha"] = 5,
        ["OneMinusSrcColor"] = 6,
        ["DstAlpha"] = 7,
        ["OneMinusDstAlpha"] = 8,
        ["SrcAlphaSaturate"] = 9,
        ["OneMinusSrcAlpha"] = 10,
    };

    internal static readonly Dictionary<string, int> BlendOp = new(StringComparer.OrdinalIgnoreCase)
    {
        ["Add"] = 0,
        ["Sub"] = 1,
        ["RevSub"] = 2,
        ["Min"] = 3,
        ["Max"] = 4,
        ["LogicalClear"] = 5,
        ["LogicalSet"] = 6,
        ["LogicalCopy"] = 7,
        ["LogicalCopyInverted"] = 8,
        ["LogicalNoop"] = 9,
        ["LogicalInvert"] = 10,
        ["LogicalAnd"] = 11,
        ["LogicalNand"] = 12,
        ["LogicalOr"] = 13,
        ["LogicalNor"] = 14,
        ["LogicalXor"] = 15,
        ["LogicalEquiv"] = 16,
        ["LogicalAndReverse"] = 17,
        ["LogicalAndInverted"] = 18,
        ["LogicalOrReverse"] = 19,
        ["LogicalOrInverted"] = 20,
        ["Multiply"] = 21,
        ["Screen"] = 22,
        ["Overlay"] = 23,
        ["Darken"] = 24,
        ["Lighten"] = 25,
        ["ColorDodge"] = 26,
        ["ColorBurn"] = 27,
        ["HardLight"] = 28,
        ["SoftLight"] = 29,
        ["Difference"] = 30,
        ["Exclusion"] = 31,
        ["HSLHue"] = 32,
        ["HSLSaturation"] = 33,
        ["HSLColor"] = 34,
        ["HSLLuminosity"] = 35,
    };

    internal static readonly Dictionary<string, int> StencilOp = new(StringComparer.OrdinalIgnoreCase)
    {
        ["Keep"] = 0,
        ["Zero"] = 1,
        ["Replace"] = 2,
        ["IncrSat"] = 3,
        ["DecrSat"] = 4,
        ["Invert"] = 5,
        ["IncrWrap"] = 6,
        ["DecrWrap"] = 7,
    };

    private static readonly string[] CullNames = ["Off", "Front", "Back"];
    private static readonly string[] OnOffNames = ["Off", "On"];
    private static readonly string[] CompareNames =
        ["Off", "Never", "Less", "Equal", "LEqual", "Greater", "NotEqual", "GEqual", "Always"];
    private static readonly string[] BlendFactorNames =
    [
        "Zero", "One", "DstColor", "SrcColor", "OneMinusDstColor", "SrcAlpha",
        "OneMinusSrcColor", "DstAlpha", "OneMinusDstAlpha", "SrcAlphaSaturate", "OneMinusSrcAlpha",
    ];
    private static readonly string[] BlendOpNames =
    [
        "Add", "Sub", "RevSub", "Min", "Max",
        "LogicalClear", "LogicalSet", "LogicalCopy", "LogicalCopyInverted", "LogicalNoop",
        "LogicalInvert", "LogicalAnd", "LogicalNand", "LogicalOr", "LogicalNor",
        "LogicalXor", "LogicalEquiv", "LogicalAndReverse", "LogicalAndInverted",
        "LogicalOrReverse", "LogicalOrInverted",
        "Multiply", "Screen", "Overlay", "Darken", "Lighten",
        "ColorDodge", "ColorBurn", "HardLight", "SoftLight", "Difference", "Exclusion",
        "HSLHue", "HSLSaturation", "HSLColor", "HSLLuminosity",
    ];
    private static readonly string[] StencilOpNames =
        ["Keep", "Zero", "Replace", "IncrSat", "DecrSat", "Invert", "IncrWrap", "DecrWrap"];
    private static readonly Regex QueueOperatorWhitespaceRegex = new(@"\s*([+-])\s*", RegexOptions.Compiled);

    internal static ParsedStateValue ToExpected(ShaderStateValue? value, double defaultVal)
    {
        if (value is null)
            return ParsedStateValue.Literal(defaultVal);

        if (!string.IsNullOrEmpty(value.Name) &&
            !value.Name.Equals(NonInitName, StringComparison.Ordinal))
        {
            return ParsedStateValue.Property(value.Name);
        }

        return ParsedStateValue.Literal(value.Val);
    }

    internal static bool ValuesEqual(ParsedStateValue a, ParsedStateValue b)
    {
        if (a.IsUnknown || b.IsUnknown)
            return false;

        if (a.IsProperty || b.IsProperty)
            return a.IsProperty && b.IsProperty && string.Equals(a.PropertyName, b.PropertyName, StringComparison.Ordinal);

        return Math.Abs(a.LiteralValue - b.LiteralValue) < FloatEpsilon;
    }

    internal static string NormalizeQueueTag(string queue)
    {
        var normalized = QueueOperatorWhitespaceRegex.Replace(queue.Trim(), "$1");
        return normalized.EndsWith("+0", StringComparison.Ordinal) || normalized.EndsWith("-0", StringComparison.Ordinal)
            ? normalized[..^2]
            : normalized;
    }

    internal static bool TryGetTag(Dictionary<string, string>? tags, string key, out string value)
    {
        if (tags is not null)
        {
            foreach (var kv in tags)
            {
                if (kv.Key.Equals(key, StringComparison.OrdinalIgnoreCase))
                {
                    value = kv.Value;
                    return true;
                }
            }
        }

        value = string.Empty;
        return false;
    }

    internal static string FormatCull(ParsedStateValue v) => FormatNamedEnum(v, CullNames);

    internal static string FormatOnOff(ParsedStateValue v) => FormatNamedEnum(v, OnOffNames);

    internal static string FormatCompare(ParsedStateValue v) => FormatNamedEnum(v, CompareNames);

    internal static string FormatStencilOp(ParsedStateValue v) => FormatNamedEnum(v, StencilOpNames);

    internal static string FormatBlendTuple(
        ParsedStateValue src,
        ParsedStateValue dst,
        ParsedStateValue srcA,
        ParsedStateValue dstA)
    {
        if (!src.IsProperty && !dst.IsProperty && !srcA.IsProperty && !dstA.IsProperty &&
            !src.IsUnknown && !dst.IsUnknown && !srcA.IsUnknown && !dstA.IsUnknown &&
            Math.Abs(src.LiteralValue - 1) < FloatEpsilon &&
            Math.Abs(dst.LiteralValue) < FloatEpsilon &&
            Math.Abs(srcA.LiteralValue - 1) < FloatEpsilon &&
            Math.Abs(dstA.LiteralValue) < FloatEpsilon)
        {
            return "Off (One Zero)";
        }

        var colorPart = $"{FormatBareEnum(src, BlendFactorNames)} {FormatBareEnum(dst, BlendFactorNames)}";
        return ValuesEqual(src, srcA) && ValuesEqual(dst, dstA)
            ? colorPart
            : $"{colorPart}, {FormatBareEnum(srcA, BlendFactorNames)} {FormatBareEnum(dstA, BlendFactorNames)}";
    }

    internal static string FormatBlendOpTuple(ParsedStateValue op, ParsedStateValue opA)
    {
        var colorPart = FormatBareEnum(op, BlendOpNames);
        return ValuesEqual(op, opA) ? colorPart : $"{colorPart}, {FormatBareEnum(opA, BlendOpNames)}";
    }

    internal static string FormatColorMask(ParsedStateValue v)
    {
        if (v.IsProperty)
            return $"[{v.PropertyName}]";
        if (v.IsUnknown)
            return $"'{v.UnknownText}'";

        var mask = (int)Math.Round(v.LiteralValue);
        if (mask == 0)
            return "0";

        if (mask is > 0 and <= 15)
        {
            var sb = new StringBuilder(4);
            if ((mask & 8) != 0) sb.Append('R');
            if ((mask & 4) != 0) sb.Append('G');
            if ((mask & 2) != 0) sb.Append('B');
            if ((mask & 1) != 0) sb.Append('A');
            return $"{sb} ({mask})";
        }

        return mask.ToString(CultureInfo.InvariantCulture);
    }

    internal static string FormatNumber(ParsedStateValue v)
    {
        if (v.IsProperty)
            return $"[{v.PropertyName}]";
        if (v.IsUnknown)
            return $"'{v.UnknownText}'";

        var val = Math.Abs(v.LiteralValue) < FloatEpsilon ? 0.0 : v.LiteralValue;
        return val.ToString("G6", CultureInfo.InvariantCulture);
    }

    internal static ParsedStateValue ParseValue(ShaderLabToken token, Dictionary<string, int> keywords)
    {
        if (token.Kind == ShaderLabTokenKind.BracketRef)
            return ParsedStateValue.Property(token.Value);

        if (token.Kind == ShaderLabTokenKind.Word)
        {
            if (keywords.TryGetValue(token.Value, out var enumVal))
                return ParsedStateValue.Literal(enumVal);

            if (double.TryParse(token.Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var num))
                return ParsedStateValue.Literal(num);
        }

        return ParsedStateValue.Unknown(token.Value);
    }

    internal static ParsedStateValue ParseNumericOrProperty(ShaderLabToken token)
    {
        if (token.Kind == ShaderLabTokenKind.BracketRef)
            return ParsedStateValue.Property(token.Value);

        if (token.Kind == ShaderLabTokenKind.Word &&
            double.TryParse(token.Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var num))
        {
            return ParsedStateValue.Literal(num);
        }

        return ParsedStateValue.Unknown(token.Value);
    }

    internal static ParsedStateValue ParseColorMask(ShaderLabToken token)
    {
        if (token.Kind == ShaderLabTokenKind.BracketRef)
            return ParsedStateValue.Property(token.Value);

        if (token.Kind == ShaderLabTokenKind.Word)
        {
            if (token.Value == "0")
                return ParsedStateValue.Literal(0);

            if (token.Value.Length > 0)
            {
                var mask = 0;
                var allChannels = true;
                foreach (var ch in token.Value)
                {
                    switch (char.ToUpperInvariant(ch))
                    {
                        case 'R': mask |= 8; break;
                        case 'G': mask |= 4; break;
                        case 'B': mask |= 2; break;
                        case 'A': mask |= 1; break;
                        default: allChannels = false; break;
                    }
                }

                if (allChannels)
                    return ParsedStateValue.Literal(mask);
            }

            if (int.TryParse(token.Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var numericMask))
                return ParsedStateValue.Literal(numericMask);
        }

        return ParsedStateValue.Unknown(token.Value);
    }

    private static string FormatNamedEnum(ParsedStateValue v, string[] names)
    {
        if (v.IsProperty)
            return $"[{v.PropertyName}]";
        if (v.IsUnknown)
            return $"'{v.UnknownText}'";

        var iv = (int)Math.Round(v.LiteralValue);
        return iv >= 0 && iv < names.Length
            ? $"{names[iv]} ({iv})"
            : iv.ToString(CultureInfo.InvariantCulture);
    }

    private static string FormatBareEnum(ParsedStateValue v, string[] names)
    {
        if (v.IsProperty)
            return $"[{v.PropertyName}]";
        if (v.IsUnknown)
            return $"'{v.UnknownText}'";

        var iv = (int)Math.Round(v.LiteralValue);
        return iv >= 0 && iv < names.Length
            ? names[iv]
            : iv.ToString(CultureInfo.InvariantCulture);
    }
}
