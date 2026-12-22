using System.Buffers.Binary;
using System.Globalization;

namespace Sfm.UnityShaderCompiler;

public static class UscResponseParser
{
    private static readonly string[] Tier3PlatformKeywords =
    [
        "UNITY_PBS_USE_BRDF1",
        "UNITY_SPECCUBE_BOX_PROJECTION",
        "UNITY_SPECCUBE_BLENDING",
        "UNITY_ENABLE_REFLECTION_BUFFERS",
        "UNITY_LIGHT_PROBE_PROXY_VOLUME",
        "UNITY_USE_DITHER_MASK_FOR_ALPHABLENDED_SHADOWS",
        "UNITY_HARDWARE_TIER3",
    ];

    public static string[] BuildPlatformKeywords(
        bool gammaColorSpace,
        string? lightmapEncoding,
        bool defaultRgbM)
    {
        var keywords = new List<string>(Tier3PlatformKeywords);
        if (gammaColorSpace)
            keywords.Add("UNITY_COLORSPACE_GAMMA");

        var resolvedLm = !string.IsNullOrWhiteSpace(lightmapEncoding)
            ? lightmapEncoding.Trim().ToLowerInvariant()
            : (defaultRgbM ? "rgbm" : "hdr");

        keywords.Add(resolvedLm switch
        {
            "rgbm" => "UNITY_LIGHTMAP_RGBM_ENCODING",
            "dldr" => "UNITY_LIGHTMAP_DLDR_ENCODING",
            _ => "UNITY_LIGHTMAP_FULL_HDR",
        });

        return [.. keywords];
    }

    public static UscError ParseErrorLine(string headerLine, string message)
    {
        var tokens = headerLine.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var level = tokens.Length > 1 && int.TryParse(tokens[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsedLevel)
            ? parsedLevel
            : (int)UscErrorSeverity.Error;
        var line = tokens.Length > 3 && int.TryParse(tokens[3], NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsedLine)
            ? parsedLine
            : 0;
        return new UscError(level, line, message);
    }

    /// <summary>
    /// Parses Unity 2017–2022 reflection lines where binding slots are single integers.
    /// </summary>
    public static void ParseBindingLine(
        string line,
        string head,
        CompiledStageBindings bindings,
        ref ShaderCbLayout? currentCb)
    {
        var parts = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (TryParseCommonCbOrConst(parts, head, bindings, ref currentCb))
            return;

        if (head == "cbbind:" && parts.Length >= 3)
        {
            AssignCbSlot(bindings, parts[1], int.Parse(parts[2], CultureInfo.InvariantCulture));
        }
        else if (head == "texbind:" && parts.Length >= 6)
        {
            bindings.Textures.Add(new ShaderTexSlot(
                Name: parts[1],
                TSlot: int.Parse(parts[2], CultureInfo.InvariantCulture),
                SSlot: int.Parse(parts[3], CultureInfo.InvariantCulture)));
        }
    }

    /// <summary>
    /// Parses Unity 6000.7+ reflection lines where binding slots use 6-int binding tuples:
    /// <c>cbbind: &lt;name&gt; {t0} {bindIndex} {set} {t3} {t4} {t5}</c>
    /// <c>texbind: &lt;name&gt; {texTuple×6} {samplerTuple×6} {flags} {dim}</c>.
    /// </summary>
    public static void ParseBindingLineV6(
        string line,
        string head,
        CompiledStageBindings bindings,
        ref ShaderCbLayout? currentCb)
    {
        var parts = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (TryParseCommonCbOrConst(parts, head, bindings, ref currentCb))
            return;

        if (head == "cbbind:" && parts.Length >= 8)
        {
            AssignCbSlot(bindings, parts[1], int.Parse(parts[3], CultureInfo.InvariantCulture));
        }
        else if (head == "texbind:" && parts.Length >= 16)
        {
            bindings.Textures.Add(new ShaderTexSlot(
                Name: parts[1],
                TSlot: int.Parse(parts[3], CultureInfo.InvariantCulture),
                SSlot: int.Parse(parts[9], CultureInfo.InvariantCulture)));
        }
    }

    public static byte[] ExtractDxbc(ReadOnlySpan<byte> blob)
    {
        var idx = blob.IndexOf("DXBC"u8);
        if (idx < 0 || idx + 28 > blob.Length)
            return [];

        var total = (int)BinaryPrimitives.ReadUInt32LittleEndian(blob.Slice(idx + 0x18, 4));
        var length = total > 0 && idx + total <= blob.Length ? total : blob.Length - idx;
        return blob.Slice(idx, length).ToArray();
    }

    private static bool TryParseCommonCbOrConst(
        string[] parts,
        string head,
        CompiledStageBindings bindings,
        ref ShaderCbLayout? currentCb)
    {
        if (head == "cb:" && parts.Length >= 3)
        {
            var name = parts[1];
            var size = int.Parse(parts[2], CultureInfo.InvariantCulture);
            if (!bindings.ConstantBuffers.TryGetValue(name, out currentCb))
            {
                currentCb = new ShaderCbLayout { Name = name, Size = size };
                bindings.ConstantBuffers[name] = currentCb;
            }
            else if (size > currentCb.Size)
            {
                currentCb.Size = size;
            }

            return true;
        }

        if (head == "const:" && parts.Length >= 8 && currentCb is not null)
        {
            currentCb.Vars.Add(new ShaderVarBinding(
                Name: parts[1],
                Offset: int.Parse(parts[2], CultureInfo.InvariantCulture),
                IsMatrix: int.Parse(parts[4], CultureInfo.InvariantCulture) != 0,
                Rows: int.Parse(parts[5], CultureInfo.InvariantCulture),
                Cols: int.Parse(parts[6], CultureInfo.InvariantCulture),
                ArraySize: int.Parse(parts[7], CultureInfo.InvariantCulture)));
            return true;
        }

        return false;
    }

    private static void AssignCbSlot(CompiledStageBindings bindings, string name, int slot)
    {
        if (!bindings.ConstantBuffers.TryGetValue(name, out var cb))
        {
            cb = new ShaderCbLayout { Name = name, Size = 0 };
            bindings.ConstantBuffers[name] = cb;
        }

        cb.Slot = slot;
    }
}
