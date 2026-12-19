using System.Globalization;
using System.Text;

namespace Sfm.Tools.Services.Il2Cpp;

internal readonly record struct Il2CppImageRecord(int ImageIndex, string Name, int StartTypeDef);

internal readonly record struct Il2CppTypeRecord(
    int Id,
    int TypeDefIndex,
    string Image,
    string Namespace,
    string Kind,
    string Name,
    string Declaration,
    int DumpLine);

internal readonly record struct Il2CppFieldRecord(
    int TypeId,
    string Name,
    string TypeName,
    long? Offset,
    string? OffsetHex,
    int IsStatic,
    int IsConst,
    string Declaration,
    int DumpLine);

internal readonly record struct Il2CppDumpMethodRecord(
    int TypeId,
    long? Rva,
    string? RvaHex,
    long? FileOffset,
    long? Va,
    string? VaHex,
    int? Slot,
    string Declaration,
    int DumpLine);

internal sealed record Il2CppDumpParseResult(
    long ImageBase,
    List<Il2CppImageRecord> Images,
    List<Il2CppTypeRecord> Types,
    List<Il2CppFieldRecord> Fields,
    List<Il2CppDumpMethodRecord> DumpMethods);

internal static class Il2CppDumpParser
{
    private const string ImagePrefix = "// Image ";
    private const string NamespacePrefix = "// Namespace: ";
    private const string TypeDefMarker = "// TypeDefIndex: ";
    private const string RvaPrefix = "\t// RVA: ";

    private static readonly string[] TypeKeywords = ["class", "struct", "enum", "interface"];

    public static Il2CppDumpParseResult Parse(string dumpCsPath)
    {
        var imageBase = DetectImageBase(dumpCsPath);

        var images = new List<Il2CppImageRecord>();
        var imageStarts = new List<int>();
        var imageNames = new List<string>();
        var types = new List<Il2CppTypeRecord>();
        var fields = new List<Il2CppFieldRecord>();
        var methods = new List<Il2CppDumpMethodRecord>();

        var currentNs = string.Empty;
        var currentTypeId = 0;
        var inFields = false;
        (long? Rva, long? FileOffset, long? Va, int? Slot)? pendingRva = null;

        using var reader = new StreamReader(dumpCsPath, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
        var lineno = 0;
        while (reader.ReadLine() is { } line)
        {
            lineno++;
            if (line.Length == 0)
                continue;

            if (TryParseImageLine(line, out var imgIdx, out var imgName, out var startTd))
            {
                images.Add(new Il2CppImageRecord(imgIdx, imgName, startTd));
                imageStarts.Add(startTd);
                imageNames.Add(imgName);
                continue;
            }

            if (line.StartsWith(NamespacePrefix, StringComparison.Ordinal))
            {
                currentNs = line[NamespacePrefix.Length..].Trim();
                continue;
            }

            if (line[0] != '\t')
            {
                if (line == "{")
                    continue;

                if (line == "}")
                {
                    currentTypeId = 0;
                    inFields = false;
                    pendingRva = null;
                    continue;
                }

                if (TryParseTypeDefLine(line, out var decl, out var tdIdx))
                {
                    ExtractTypeKindAndName(decl, out var kind, out var typeName);
                    var resolvedImage = ResolveImageName(imageStarts, imageNames, tdIdx);
                    currentTypeId = types.Count + 1;
                    types.Add(new Il2CppTypeRecord(
                        currentTypeId,
                        tdIdx,
                        resolvedImage,
                        currentNs,
                        kind,
                        typeName,
                        decl,
                        lineno));
                    inFields = false;
                    pendingRva = null;
                    continue;
                }
            }

            if (currentTypeId == 0)
                continue;

            var stripped = line.Trim();
            if (stripped == "// Fields")
            {
                inFields = true;
                pendingRva = null;
                continue;
            }

            if (stripped is "// Methods" or "// Properties")
            {
                inFields = false;
                pendingRva = null;
                continue;
            }

            if (TryParseRvaLine(line, out var rva, out var fileOffset, out var va, out var slot))
            {
                if (va is null && rva is not null)
                    va = imageBase + rva.Value;
                pendingRva = (rva, fileOffset, va, slot);
                continue;
            }

            if (pendingRva is { } rvaInfo &&
                line[0] == '\t' &&
                !stripped.StartsWith("//", StringComparison.Ordinal) &&
                !stripped.StartsWith('['))
            {
                var methodDecl = stripped.EndsWith(" { }", StringComparison.Ordinal)
                    ? stripped[..^4].Trim()
                    : stripped;
                var rvaHex = rvaInfo.Rva is { } rv ? $"0x{rv:X}" : null;
                var vaHex = rvaInfo.Va is { } vv ? $"0x{vv:X}" : null;
                methods.Add(new Il2CppDumpMethodRecord(
                    currentTypeId,
                    rvaInfo.Rva,
                    rvaHex,
                    rvaInfo.FileOffset,
                    rvaInfo.Va,
                    vaHex,
                    rvaInfo.Slot,
                    methodDecl,
                    lineno));
                pendingRva = null;
                continue;
            }

            if (inFields && TryParseFieldLine(line, out var fieldDecl, out var offsetHex, out var offsetVal))
            {
                SplitFieldTypeAndName(fieldDecl, out var fieldType, out var fieldName, out var isStatic, out var isConst);
                fields.Add(new Il2CppFieldRecord(
                    currentTypeId,
                    fieldName,
                    fieldType,
                    offsetVal,
                    offsetHex,
                    isStatic,
                    isConst,
                    fieldDecl,
                    lineno));
            }
        }

        return new Il2CppDumpParseResult(imageBase, images, types, fields, methods);
    }

    private static long DetectImageBase(string dumpCsPath)
    {
        using var reader = new StreamReader(dumpCsPath, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
        while (reader.ReadLine() is { } line)
        {
            if (TryParseRvaLine(line, out var rva, out _, out var va, out _) &&
                rva is { } r && va is { } v && v > r)
            {
                return v - r;
            }
        }

        return Il2CppSchema.DefaultImageBase;
    }

    private static bool TryParseImageLine(string line, out int index, out string name, out int startTypeDef)
    {
        index = 0;
        name = string.Empty;
        startTypeDef = 0;

        if (!line.StartsWith(ImagePrefix, StringComparison.Ordinal))
            return false;

        var span = line.AsSpan(ImagePrefix.Length).TrimEnd();
        var colon = span.IndexOf(": ", StringComparison.Ordinal);
        if (colon <= 0 || !int.TryParse(span[..colon], NumberStyles.None, CultureInfo.InvariantCulture, out index))
            return false;

        var rest = span[(colon + 2)..];
        var dash = rest.LastIndexOf(" - ", StringComparison.Ordinal);
        if (dash <= 0)
            return false;

        if (!int.TryParse(rest[(dash + 3)..], NumberStyles.None, CultureInfo.InvariantCulture, out startTypeDef))
            return false;

        name = rest[..dash].ToString();
        return name.Length > 0;
    }

    private static bool TryParseTypeDefLine(string line, out string declaration, out int typeDefIndex)
    {
        declaration = string.Empty;
        typeDefIndex = 0;

        var markerIdx = line.LastIndexOf(TypeDefMarker, StringComparison.Ordinal);
        if (markerIdx <= 0)
            return false;

        var idSpan = line.AsSpan(markerIdx + TypeDefMarker.Length).TrimEnd();
        if (idSpan.Length == 0 || !int.TryParse(idSpan, NumberStyles.None, CultureInfo.InvariantCulture, out typeDefIndex))
            return false;

        var declSpan = line.AsSpan(0, markerIdx).Trim();
        if (declSpan.Length == 0)
            return false;

        declaration = declSpan.ToString();
        return true;
    }

    private static void ExtractTypeKindAndName(string decl, out string kind, out string name)
    {
        var span = decl.AsSpan();
        var pos = 0;
        while (pos < span.Length)
        {
            while (pos < span.Length && char.IsWhiteSpace(span[pos]))
                pos++;
            if (pos >= span.Length)
                break;

            var tokenStart = pos;
            while (pos < span.Length && (char.IsLetterOrDigit(span[pos]) || span[pos] == '_'))
                pos++;

            if (pos == tokenStart)
            {
                pos++;
                continue;
            }

            var token = span[tokenStart..pos];
            var matchedKind = FindTypeKeyword(token);
            if (matchedKind is not null && pos < span.Length && char.IsWhiteSpace(span[pos]))
            {
                var nameStart = pos;
                while (nameStart < span.Length && char.IsWhiteSpace(span[nameStart]))
                    nameStart++;

                var nameEnd = ScanTypeNameEnd(span, nameStart);
                if (nameEnd > nameStart)
                {
                    kind = matchedKind;
                    name = span[nameStart..nameEnd].ToString();
                    return;
                }
            }
        }

        kind = string.Empty;
        name = decl;
    }

    private static string? FindTypeKeyword(ReadOnlySpan<char> token)
    {
        foreach (var kw in TypeKeywords)
        {
            if (token.Equals(kw, StringComparison.Ordinal))
                return kw;
        }

        return null;
    }

    private static int ScanTypeNameEnd(ReadOnlySpan<char> span, int start)
    {
        var i = start;
        while (i < span.Length)
        {
            var segStart = i;
            while (i < span.Length && !char.IsWhiteSpace(span[i]) && span[i] is not (':' or '{' or '<' or '.'))
                i++;
            if (i == segStart)
                break;

            if (i < span.Length && span[i] == '<')
            {
                var close = span[(i + 1)..].IndexOf('>');
                if (close < 0)
                    break;
                i += close + 2;
            }

            if (i < span.Length && span[i] == '.')
            {
                var nextPos = i + 1;
                if (nextPos < span.Length && !char.IsWhiteSpace(span[nextPos]) && span[nextPos] is not (':' or '{' or '<' or '.'))
                {
                    i = nextPos;
                    continue;
                }
            }

            break;
        }

        return i;
    }

    private static string ResolveImageName(List<int> imageStarts, List<string> imageNames, int typeDefIndex)
    {
        if (imageStarts.Count == 0)
            return string.Empty;

        var pos = imageStarts.BinarySearch(typeDefIndex);
        if (pos < 0)
        {
            pos = ~pos - 1;
        }
        else
        {
            while (pos + 1 < imageStarts.Count && imageStarts[pos + 1] == typeDefIndex)
                pos++;
        }

        return pos >= 0 ? imageNames[pos] : string.Empty;
    }

    private static bool TryParseRvaLine(string line, out long? rva, out long? fileOffset, out long? va, out int? slot)
    {
        rva = null;
        fileOffset = null;
        va = null;
        slot = null;

        if (!line.StartsWith(RvaPrefix, StringComparison.Ordinal))
            return false;

        var rest = line.AsSpan(RvaPrefix.Length).TrimEnd();
        if (!TryConsumeToken(ref rest, out var rvaTok) || !TryParseAutoInt(rvaTok, out rva))
            return false;

        if (!TryConsumeLiteral(ref rest, "Offset:") ||
            !TryConsumeToken(ref rest, out var offTok) ||
            !TryParseAutoInt(offTok, out fileOffset))
        {
            return false;
        }

        if (TryConsumeLiteral(ref rest, "VA:"))
        {
            if (!TryConsumeToken(ref rest, out var vaTok) ||
                !vaTok.StartsWith("0x", StringComparison.OrdinalIgnoreCase) ||
                !long.TryParse(vaTok[2..], NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out var parsedVa))
            {
                return false;
            }

            va = parsedVa;
        }

        if (TryConsumeLiteral(ref rest, "Slot:"))
        {
            if (!TryConsumeToken(ref rest, out var slotTok) ||
                !int.TryParse(slotTok, NumberStyles.None, CultureInfo.InvariantCulture, out var parsedSlot))
            {
                return false;
            }

            slot = parsedSlot;
        }

        return rest.Trim().Length == 0;
    }

    private static bool TryConsumeLiteral(ref ReadOnlySpan<char> span, string literal)
    {
        var trimmed = span.TrimStart();
        if (!trimmed.StartsWith(literal, StringComparison.Ordinal))
            return false;

        var after = trimmed[literal.Length..];
        if (after.Length > 0 && !char.IsWhiteSpace(after[0]))
            return false;

        span = after;
        return true;
    }

    private static bool TryConsumeToken(ref ReadOnlySpan<char> span, out ReadOnlySpan<char> token)
    {
        var trimmed = span.TrimStart();
        if (trimmed.Length == 0)
        {
            token = default;
            return false;
        }

        var end = 0;
        while (end < trimmed.Length && !char.IsWhiteSpace(trimmed[end]))
            end++;

        token = trimmed[..end];
        span = trimmed[end..];
        return true;
    }

    private static bool TryParseAutoInt(ReadOnlySpan<char> text, out long? value)
    {
        value = null;
        if (text.Length == 0)
            return false;

        var negative = text[0] == '-';
        var digits = negative ? text[1..] : text;

        long parsed;
        if (digits.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
        {
            if (!long.TryParse(digits[2..], NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out parsed))
                return false;
        }
        else if (!long.TryParse(digits, NumberStyles.None, CultureInfo.InvariantCulture, out parsed))
        {
            return false;
        }

        if (negative)
            parsed = -parsed;

        value = parsed < 0 ? null : parsed;
        return true;
    }

    private static bool TryParseFieldLine(string line, out string declaration, out string? offsetHex, out long? offsetValue)
    {
        declaration = string.Empty;
        offsetHex = null;
        offsetValue = null;

        if (line.Length < 3 || line[0] != '\t' || line[1] == '/')
            return false;

        var body = line.AsSpan(1).TrimEnd();
        var semi = body.LastIndexOf(';');
        if (semi <= 0)
            return false;

        var tail = body[(semi + 1)..].Trim();
        if (tail.Length > 0)
        {
            if (!tail.StartsWith("//", StringComparison.Ordinal))
                return false;

            var hexSpan = tail[2..].Trim();
            if (!hexSpan.StartsWith("0x", StringComparison.OrdinalIgnoreCase) ||
                !long.TryParse(hexSpan[2..], NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out var parsedOff))
            {
                return false;
            }

            offsetHex = hexSpan.ToString();
            offsetValue = parsedOff;
        }

        declaration = body[..semi].Trim().ToString();
        return declaration.Length > 0;
    }

    private static void SplitFieldTypeAndName(
        string decl,
        out string fieldType,
        out string fieldName,
        out int isStatic,
        out int isConst)
    {
        var eqIdx = decl.IndexOf('=');
        var lhs = (eqIdx >= 0 ? decl[..eqIdx] : decl).Trim();

        var lastWs = -1;
        for (var i = lhs.Length - 1; i >= 0; i--)
        {
            if (char.IsWhiteSpace(lhs[i]))
            {
                lastWs = i;
                break;
            }
        }

        if (lastWs >= 0)
        {
            fieldType = lhs[..lastWs].TrimEnd();
            fieldName = lhs[(lastWs + 1)..];
        }
        else
        {
            fieldType = string.Empty;
            fieldName = lhs;
        }

        isStatic = 0;
        isConst = 0;
        foreach (var token in fieldType.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries))
        {
            if (token == "static")
                isStatic = 1;
            else if (token == "const")
                isConst = 1;
        }
    }
}
