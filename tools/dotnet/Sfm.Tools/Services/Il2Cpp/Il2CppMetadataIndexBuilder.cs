using System.Globalization;
using JetBrains.Annotations;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;
using Sfm.Common.Services;
using Sfm.Common.Services.Serialization;

namespace Sfm.Tools.Services.Il2Cpp;

[UsedImplicitly(ImplicitUseTargetFlags.WithMembers)]
public sealed record Il2CppIndexBuildSummary(
    string OutputPath,
    string ImageBaseHex,
    int Images,
    int Types,
    int Fields,
    int DumpMethods,
    int ScriptMethods,
    int FunctionRanges,
    int Strings,
    int ScriptMetadata,
    int ScriptMetadataMethods);

public interface IIl2CppMetadataIndexBuilder
{
    Il2CppIndexBuildSummary Build(string dataDir, string? outputPath = null);
}

public sealed class Il2CppMetadataIndexBuilder(
    ISerializationService serializer,
    ILogger<Il2CppMetadataIndexBuilder> logger) : IIl2CppMetadataIndexBuilder
{
    private readonly ISerializationService _serializer = serializer;
    private readonly ILogger<Il2CppMetadataIndexBuilder> _logger = logger;

    public Il2CppIndexBuildSummary Build(string dataDir, string? outputPath = null)
    {
        var fullDataDir = Path.GetFullPath(dataDir);
        var scriptJsonPath = Path.Combine(fullDataDir, "script.json");
        var dumpCsPath = Path.Combine(fullDataDir, "dump.cs");
        var stringLiteralPath = Path.Combine(fullDataDir, "stringliteral.json");

        if (!File.Exists(scriptJsonPath))
            throw new FileNotFoundException($"Missing required input: '{scriptJsonPath}'.", scriptJsonPath);
        if (!File.Exists(dumpCsPath))
            throw new FileNotFoundException($"Missing required input: '{dumpCsPath}'.", dumpCsPath);

        var fullOutput = Path.GetFullPath(string.IsNullOrWhiteSpace(outputPath)
            ? Path.Combine(fullDataDir, "il2cpp.sqlite")
            : outputPath);

        var scriptData = _serializer.Deserialize<Il2CppScriptJson>(
            File.ReadAllText(scriptJsonPath),
            SerializationFormat.Json);
        var dump = Il2CppDumpParser.Parse(dumpCsPath);
        var imageBase = dump.ImageBase;

        var scriptMethods = scriptData.ScriptMethod ?? [];
        var scriptStrings = scriptData.ScriptString ?? [];
        var scriptMetadata = scriptData.ScriptMetadata ?? [];
        var scriptMetadataMethods = scriptData.ScriptMetadataMethod ?? [];
        var addresses = scriptData.Addresses ?? [];

        if (scriptStrings.Count == 0 && File.Exists(stringLiteralPath))
        {
            var rawLiterals = _serializer.Deserialize<List<Il2CppStringLiteralJson>>(
                File.ReadAllText(stringLiteralPath),
                SerializationFormat.Json);
            scriptStrings = rawLiterals
                .Select(item => new Il2CppScriptStringJson(ParseHexAddress(item.Address), item.Value))
                .ToList();
        }

        var rvaToName = new Dictionary<long, string>();
        foreach (var method in scriptMethods)
            rvaToName.TryAdd(method.Address, method.Name);

        var functionRangeCount = Math.Max(0, addresses.Count - 1);

        FileOps.WriteAtomic(fullOutput, tempOutput =>
        {
            using var conn = new SqliteConnection($"Data Source={tempOutput};Pooling=False");
            conn.Open();
            ExecuteNonQuery(conn, """
                PRAGMA journal_mode = OFF;
                PRAGMA synchronous = OFF;
                PRAGMA temp_store = MEMORY;
                """);
            ExecuteNonQuery(conn, Il2CppSchema.CreateTablesSql);

            using var tx = conn.BeginTransaction();

            InsertImages(conn, tx, dump.Images);
            InsertTypes(conn, tx, dump.Types);
            InsertFields(conn, tx, dump.Fields);
            InsertDumpMethods(conn, tx, dump.DumpMethods);
            InsertScriptMethods(conn, tx, scriptMethods, imageBase);
            InsertFunctionRanges(conn, tx, addresses, rvaToName, imageBase);
            InsertStrings(conn, tx, scriptStrings, imageBase);
            InsertScriptMetadata(conn, tx, scriptMetadata, imageBase);
            InsertScriptMetadataMethods(conn, tx, scriptMetadataMethods, imageBase);

            ExecuteNonQuery(conn, Il2CppSchema.CreateIndexesSql, tx);

            InsertMeta(conn, tx, new (string Key, string Value)[]
            {
                ("image_base", imageBase.ToString(CultureInfo.InvariantCulture)),
                ("image_base_hex", FormatHex(imageBase)),
                ("count_images", dump.Images.Count.ToString(CultureInfo.InvariantCulture)),
                ("count_types", dump.Types.Count.ToString(CultureInfo.InvariantCulture)),
                ("count_fields", dump.Fields.Count.ToString(CultureInfo.InvariantCulture)),
                ("count_dump_methods", dump.DumpMethods.Count.ToString(CultureInfo.InvariantCulture)),
                ("count_script_methods", scriptMethods.Count.ToString(CultureInfo.InvariantCulture)),
                ("count_function_ranges", functionRangeCount.ToString(CultureInfo.InvariantCulture)),
                ("count_strings", scriptStrings.Count.ToString(CultureInfo.InvariantCulture)),
                ("count_script_metadata", scriptMetadata.Count.ToString(CultureInfo.InvariantCulture)),
                ("count_script_metadata_methods", scriptMetadataMethods.Count.ToString(CultureInfo.InvariantCulture)),
            });

            tx.Commit();
        });

        var summary = new Il2CppIndexBuildSummary(
            fullOutput,
            FormatHex(imageBase),
            dump.Images.Count,
            dump.Types.Count,
            dump.Fields.Count,
            dump.DumpMethods.Count,
            scriptMethods.Count,
            functionRangeCount,
            scriptStrings.Count,
            scriptMetadata.Count,
            scriptMetadataMethods.Count);

        _logger.LogInformation(
            "Built {OutputPath}: {Types} types, {Fields} fields, {DumpMethods} dump_methods, {ScriptMethods} script_methods, {Strings} strings",
            summary.OutputPath, summary.Types, summary.Fields, summary.DumpMethods, summary.ScriptMethods, summary.Strings);

        return summary;
    }

    private static void InsertImages(SqliteConnection conn, SqliteTransaction tx, List<Il2CppImageRecord> images)
    {
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "INSERT INTO images (image_index, name, start_typedef) VALUES ($idx, $name, $start);";
        var pIdx = cmd.Parameters.Add("$idx", SqliteType.Integer);
        var pName = cmd.Parameters.Add("$name", SqliteType.Text);
        var pStart = cmd.Parameters.Add("$start", SqliteType.Integer);
        cmd.Prepare();

        foreach (var img in images)
        {
            pIdx.Value = img.ImageIndex;
            pName.Value = img.Name;
            pStart.Value = img.StartTypeDef;
            cmd.ExecuteNonQuery();
        }
    }

    private static void InsertTypes(SqliteConnection conn, SqliteTransaction tx, List<Il2CppTypeRecord> types)
    {
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            INSERT INTO types (id, typedef_index, image, namespace, kind, name, declaration, dump_line)
            VALUES ($id, $td, $img, $ns, $kind, $name, $decl, $line);
            """;
        var pId = cmd.Parameters.Add("$id", SqliteType.Integer);
        var pTd = cmd.Parameters.Add("$td", SqliteType.Integer);
        var pImg = cmd.Parameters.Add("$img", SqliteType.Text);
        var pNs = cmd.Parameters.Add("$ns", SqliteType.Text);
        var pKind = cmd.Parameters.Add("$kind", SqliteType.Text);
        var pName = cmd.Parameters.Add("$name", SqliteType.Text);
        var pDecl = cmd.Parameters.Add("$decl", SqliteType.Text);
        var pLine = cmd.Parameters.Add("$line", SqliteType.Integer);
        cmd.Prepare();

        foreach (var t in types)
        {
            pId.Value = t.Id;
            pTd.Value = t.TypeDefIndex;
            pImg.Value = t.Image;
            pNs.Value = t.Namespace;
            pKind.Value = t.Kind;
            pName.Value = t.Name;
            pDecl.Value = t.Declaration;
            pLine.Value = t.DumpLine;
            cmd.ExecuteNonQuery();
        }
    }

    private static void InsertFields(SqliteConnection conn, SqliteTransaction tx, List<Il2CppFieldRecord> fields)
    {
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            INSERT INTO fields (type_id, name, type_name, offset, offset_hex, is_static, is_const, declaration, dump_line)
            VALUES ($tid, $name, $tname, $off, $offHex, $isStatic, $isConst, $decl, $line);
            """;
        var pTid = cmd.Parameters.Add("$tid", SqliteType.Integer);
        var pName = cmd.Parameters.Add("$name", SqliteType.Text);
        var pTname = cmd.Parameters.Add("$tname", SqliteType.Text);
        var pOff = cmd.Parameters.Add("$off", SqliteType.Integer);
        var pOffHex = cmd.Parameters.Add("$offHex", SqliteType.Text);
        var pStatic = cmd.Parameters.Add("$isStatic", SqliteType.Integer);
        var pConst = cmd.Parameters.Add("$isConst", SqliteType.Integer);
        var pDecl = cmd.Parameters.Add("$decl", SqliteType.Text);
        var pLine = cmd.Parameters.Add("$line", SqliteType.Integer);
        cmd.Prepare();

        foreach (var f in fields)
        {
            pTid.Value = f.TypeId;
            pName.Value = f.Name;
            pTname.Value = f.TypeName;
            pOff.Value = f.Offset is { } off ? off : DBNull.Value;
            pOffHex.Value = f.OffsetHex is { } hex ? hex : DBNull.Value;
            pStatic.Value = f.IsStatic;
            pConst.Value = f.IsConst;
            pDecl.Value = f.Declaration;
            pLine.Value = f.DumpLine;
            cmd.ExecuteNonQuery();
        }
    }

    private static void InsertDumpMethods(SqliteConnection conn, SqliteTransaction tx, List<Il2CppDumpMethodRecord> methods)
    {
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            INSERT INTO dump_methods (type_id, rva, rva_hex, file_offset, va, va_hex, slot, declaration, dump_line)
            VALUES ($tid, $rva, $rvaHex, $foff, $va, $vaHex, $slot, $decl, $line);
            """;
        var pTid = cmd.Parameters.Add("$tid", SqliteType.Integer);
        var pRva = cmd.Parameters.Add("$rva", SqliteType.Integer);
        var pRvaHex = cmd.Parameters.Add("$rvaHex", SqliteType.Text);
        var pFoff = cmd.Parameters.Add("$foff", SqliteType.Integer);
        var pVa = cmd.Parameters.Add("$va", SqliteType.Integer);
        var pVaHex = cmd.Parameters.Add("$vaHex", SqliteType.Text);
        var pSlot = cmd.Parameters.Add("$slot", SqliteType.Integer);
        var pDecl = cmd.Parameters.Add("$decl", SqliteType.Text);
        var pLine = cmd.Parameters.Add("$line", SqliteType.Integer);
        cmd.Prepare();

        foreach (var m in methods)
        {
            pTid.Value = m.TypeId;
            pRva.Value = m.Rva is { } rva ? rva : DBNull.Value;
            pRvaHex.Value = m.RvaHex is { } rvaHex ? rvaHex : DBNull.Value;
            pFoff.Value = m.FileOffset is { } foff ? foff : DBNull.Value;
            pVa.Value = m.Va is { } va ? va : DBNull.Value;
            pVaHex.Value = m.VaHex is { } vaHex ? vaHex : DBNull.Value;
            pSlot.Value = m.Slot is { } slot ? slot : DBNull.Value;
            pDecl.Value = m.Declaration;
            pLine.Value = m.DumpLine;
            cmd.ExecuteNonQuery();
        }
    }

    private static void InsertScriptMethods(
        SqliteConnection conn,
        SqliteTransaction tx,
        List<Il2CppScriptMethodJson> methods,
        long imageBase)
    {
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            INSERT INTO script_methods (rva, rva_hex, va, va_hex, name, signature, type_signature)
            VALUES ($rva, $rvaHex, $va, $vaHex, $name, $sig, $tsig);
            """;
        var pRva = cmd.Parameters.Add("$rva", SqliteType.Integer);
        var pRvaHex = cmd.Parameters.Add("$rvaHex", SqliteType.Text);
        var pVa = cmd.Parameters.Add("$va", SqliteType.Integer);
        var pVaHex = cmd.Parameters.Add("$vaHex", SqliteType.Text);
        var pName = cmd.Parameters.Add("$name", SqliteType.Text);
        var pSig = cmd.Parameters.Add("$sig", SqliteType.Text);
        var pTsig = cmd.Parameters.Add("$tsig", SqliteType.Text);
        cmd.Prepare();

        foreach (var m in methods)
        {
            var va = imageBase + m.Address;
            pRva.Value = m.Address;
            pRvaHex.Value = FormatHex(m.Address);
            pVa.Value = va;
            pVaHex.Value = FormatHex(va);
            pName.Value = m.Name;
            pSig.Value = m.Signature ?? string.Empty;
            pTsig.Value = m.TypeSignature ?? string.Empty;
            cmd.ExecuteNonQuery();
        }
    }

    private static void InsertFunctionRanges(
        SqliteConnection conn,
        SqliteTransaction tx,
        List<long> addresses,
        Dictionary<long, string> rvaToName,
        long imageBase)
    {
        if (addresses.Count < 2)
            return;

        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            INSERT INTO function_ranges (start_rva, end_rva, start_va, end_va, name)
            VALUES ($srva, $erva, $sva, $eva, $name);
            """;
        var pSrva = cmd.Parameters.Add("$srva", SqliteType.Integer);
        var pErva = cmd.Parameters.Add("$erva", SqliteType.Integer);
        var pSva = cmd.Parameters.Add("$sva", SqliteType.Integer);
        var pEva = cmd.Parameters.Add("$eva", SqliteType.Integer);
        var pName = cmd.Parameters.Add("$name", SqliteType.Text);
        cmd.Prepare();

        for (var i = 0; i < addresses.Count - 1; i++)
        {
            var startRva = addresses[i];
            var endRva = addresses[i + 1];
            pSrva.Value = startRva;
            pErva.Value = endRva;
            pSva.Value = imageBase + startRva;
            pEva.Value = imageBase + endRva;
            pName.Value = rvaToName.TryGetValue(startRva, out var name) ? name : DBNull.Value;
            cmd.ExecuteNonQuery();
        }
    }

    private static void InsertStrings(
        SqliteConnection conn,
        SqliteTransaction tx,
        List<Il2CppScriptStringJson> strings,
        long imageBase)
    {
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            INSERT INTO strings (id, rva, rva_hex, va, va_hex, value)
            VALUES ($id, $rva, $rvaHex, $va, $vaHex, $val);
            """;
        var pId = cmd.Parameters.Add("$id", SqliteType.Integer);
        var pRva = cmd.Parameters.Add("$rva", SqliteType.Integer);
        var pRvaHex = cmd.Parameters.Add("$rvaHex", SqliteType.Text);
        var pVa = cmd.Parameters.Add("$va", SqliteType.Integer);
        var pVaHex = cmd.Parameters.Add("$vaHex", SqliteType.Text);
        var pVal = cmd.Parameters.Add("$val", SqliteType.Text);
        cmd.Prepare();

        for (var i = 0; i < strings.Count; i++)
        {
            var s = strings[i];
            var va = imageBase + s.Address;
            pId.Value = i + 1;
            pRva.Value = s.Address;
            pRvaHex.Value = FormatHex(s.Address);
            pVa.Value = va;
            pVaHex.Value = FormatHex(va);
            pVal.Value = s.Value;
            cmd.ExecuteNonQuery();
        }
    }

    private static void InsertScriptMetadata(
        SqliteConnection conn,
        SqliteTransaction tx,
        List<Il2CppScriptMetadataJson> items,
        long imageBase)
    {
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            INSERT INTO script_metadata (rva, rva_hex, va, va_hex, name, signature)
            VALUES ($rva, $rvaHex, $va, $vaHex, $name, $sig);
            """;
        var pRva = cmd.Parameters.Add("$rva", SqliteType.Integer);
        var pRvaHex = cmd.Parameters.Add("$rvaHex", SqliteType.Text);
        var pVa = cmd.Parameters.Add("$va", SqliteType.Integer);
        var pVaHex = cmd.Parameters.Add("$vaHex", SqliteType.Text);
        var pName = cmd.Parameters.Add("$name", SqliteType.Text);
        var pSig = cmd.Parameters.Add("$sig", SqliteType.Text);
        cmd.Prepare();

        foreach (var md in items)
        {
            var va = imageBase + md.Address;
            pRva.Value = md.Address;
            pRvaHex.Value = FormatHex(md.Address);
            pVa.Value = va;
            pVaHex.Value = FormatHex(va);
            pName.Value = md.Name;
            pSig.Value = md.Signature is { } sig ? sig : DBNull.Value;
            cmd.ExecuteNonQuery();
        }
    }

    private static void InsertScriptMetadataMethods(
        SqliteConnection conn,
        SqliteTransaction tx,
        List<Il2CppScriptMetadataMethodJson> items,
        long imageBase)
    {
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            INSERT INTO script_metadata_methods (rva, rva_hex, va, va_hex, name, method_rva, method_va)
            VALUES ($rva, $rvaHex, $va, $vaHex, $name, $mrva, $mva);
            """;
        var pRva = cmd.Parameters.Add("$rva", SqliteType.Integer);
        var pRvaHex = cmd.Parameters.Add("$rvaHex", SqliteType.Text);
        var pVa = cmd.Parameters.Add("$va", SqliteType.Integer);
        var pVaHex = cmd.Parameters.Add("$vaHex", SqliteType.Text);
        var pName = cmd.Parameters.Add("$name", SqliteType.Text);
        var pMrva = cmd.Parameters.Add("$mrva", SqliteType.Integer);
        var pMva = cmd.Parameters.Add("$mva", SqliteType.Integer);
        cmd.Prepare();

        foreach (var mm in items)
        {
            var va = imageBase + mm.Address;
            pRva.Value = mm.Address;
            pRvaHex.Value = FormatHex(mm.Address);
            pVa.Value = va;
            pVaHex.Value = FormatHex(va);
            pName.Value = mm.Name;
            pMrva.Value = mm.MethodAddress;
            pMva.Value = imageBase + mm.MethodAddress;
            cmd.ExecuteNonQuery();
        }
    }

    private static void InsertMeta(SqliteConnection conn, SqliteTransaction tx, (string Key, string Value)[] entries)
    {
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "INSERT INTO meta (key, value) VALUES ($key, $val);";
        var pKey = cmd.Parameters.Add("$key", SqliteType.Text);
        var pVal = cmd.Parameters.Add("$val", SqliteType.Text);
        cmd.Prepare();

        foreach (var (key, value) in entries)
        {
            pKey.Value = key;
            pVal.Value = value;
            cmd.ExecuteNonQuery();
        }
    }

    private static void ExecuteNonQuery(SqliteConnection conn, string sql, SqliteTransaction? tx = null)
    {
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = sql;
        cmd.ExecuteNonQuery();
    }

    private static string FormatHex(long value) => $"0x{value:X}";

    private static long ParseHexAddress(string raw)
    {
        var span = raw.AsSpan().Trim();
        if (span.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
            span = span[2..];
        return long.Parse(span, NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture);
    }

    [UsedImplicitly(ImplicitUseTargetFlags.WithMembers)]
    private sealed record Il2CppScriptJson(
        List<Il2CppScriptMethodJson>? ScriptMethod,
        List<Il2CppScriptStringJson>? ScriptString,
        List<Il2CppScriptMetadataJson>? ScriptMetadata,
        List<Il2CppScriptMetadataMethodJson>? ScriptMetadataMethod,
        List<long>? Addresses);

    [UsedImplicitly(ImplicitUseTargetFlags.WithMembers)]
    private sealed record Il2CppScriptMethodJson(
        long Address,
        string Name,
        string? Signature,
        string? TypeSignature);

    [UsedImplicitly(ImplicitUseTargetFlags.WithMembers)]
    private sealed record Il2CppScriptStringJson(long Address, string Value);

    [UsedImplicitly(ImplicitUseTargetFlags.WithMembers)]
    private sealed record Il2CppScriptMetadataJson(long Address, string Name, string? Signature);

    [UsedImplicitly(ImplicitUseTargetFlags.WithMembers)]
    private sealed record Il2CppScriptMetadataMethodJson(long Address, string Name, long MethodAddress);

    [UsedImplicitly(ImplicitUseTargetFlags.WithMembers)]
    private sealed record Il2CppStringLiteralJson(string Address, string Value);
}
