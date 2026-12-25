using System.Globalization;
using Microsoft.Data.Sqlite;
using Sfm.Tools.Services.Roslyn;

namespace Sfm.Tools.Services.Il2Cpp;

public readonly record struct Il2CppTypeRow(long Id, string Image);

public readonly record struct Il2CppNestedTypeRow(long Id, string QualifiedName);

public readonly record struct Il2CppFieldRow(
    string Name,
    string TypeName,
    int? Offset,
    bool IsStatic,
    bool IsConst,
    bool IsPrivate,
    bool IsInternal);

public readonly record struct Il2CppMethodRow(
    string Name,
    bool IsStatic,
    bool IsPrivate,
    int ParamCount,
    long? Rva,
    long? Va,
    string? VaHex,
    long? RangeStartRva,
    long? RangeEndRva);

public readonly record struct Il2CppComdatAlias(
    string Namespace,
    string TypeName,
    string MethodName);

public sealed class Il2CppIndex : IDisposable
{
    private readonly SqliteConnection _connection;
    private readonly Dictionary<string, IReadOnlyList<Il2CppTypeRow>> _typeResolveCache = new(StringComparer.Ordinal);
    private readonly Dictionary<long, IReadOnlyList<Il2CppFieldRow>> _fieldsCache = new();

    public Il2CppIndex(string dbPath)
    {
        _connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = dbPath,
            Mode = SqliteOpenMode.ReadOnly,
        }.ToString());
        _connection.Open();
    }

    public void Dispose() => _connection.Dispose();

    public IEnumerable<string> EnumerateStrings(out bool hasStringsTable)
    {
        using var checkCmd = _connection.CreateCommand();
        checkCmd.CommandText = "SELECT 1 FROM sqlite_master WHERE type = 'table' AND name = 'strings' LIMIT 1;";
        hasStringsTable = checkCmd.ExecuteScalar() is not null;
        return hasStringsTable ? ReadStringsCore() : [];
    }

    private IEnumerable<string> ReadStringsCore()
    {
        using var cmd = _connection.CreateCommand();
        cmd.CommandText = "SELECT value FROM strings;";
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            if (!reader.IsDBNull(0))
                yield return reader.GetString(0);
        }
    }

    public static string EscapeLike(string literal) =>
        literal
            .Replace("\\", "\\\\", StringComparison.Ordinal)
            .Replace("%", "\\%", StringComparison.Ordinal)
            .Replace("_", "\\_", StringComparison.Ordinal);

    public Il2CppTypeRow FindRequiredAssemblyType(string fullType, string assembly = "Assembly-CSharp") =>
        FindExactAssemblyType(fullType, assembly)
        ?? throw new InvalidDataException($"Type '{fullType}' not found in {assembly} metadata.");

    public Il2CppTypeRow? FindExactAssemblyType(string fullType, string assembly = "Assembly-CSharp")
    {
        var image = $"{assembly}.dll";

        for (var idx = fullType.LastIndexOf('.'); idx >= 0; idx = fullType.LastIndexOf('.', idx - 1))
        {
            var row = QueryExactAssemblyType(image, fullType[..idx], fullType[(idx + 1)..]);
            if (row is not null)
                return row;
            if (idx == 0)
                break;
        }

        return QueryExactAssemblyType(image, "", fullType);
    }

    private Il2CppTypeRow? QueryExactAssemblyType(string image, string ns, string name)
    {
        using var cmd = _connection.CreateCommand();
        cmd.CommandText = "SELECT id, image FROM types WHERE image = $image AND namespace = $ns AND name = $name LIMIT 1";
        cmd.Parameters.AddWithValue("$image", image);
        cmd.Parameters.AddWithValue("$ns", ns);
        cmd.Parameters.AddWithValue("$name", name);
        using var r = cmd.ExecuteReader();
        return r.Read() ? new Il2CppTypeRow(r.GetInt64(0), r.GetString(1)) : null;
    }

    public Il2CppTypeRow? FindType(string fullType, string? preferImage)
    {
        var candidates = ResolveTypes(fullType);
        if (candidates.Count == 0)
            return null;

        if (preferImage is not null)
        {
            foreach (var c in candidates)
            {
                if (string.Equals(c.Image, preferImage, StringComparison.OrdinalIgnoreCase))
                    return c;
            }
        }

        return candidates[0];
    }

    public IReadOnlyList<Il2CppTypeRow> ResolveTypes(string fullType)
    {
        var stripped = TypeNameHelper.StripGenericArgs(fullType);
        if (_typeResolveCache.TryGetValue(stripped, out var cached))
            return cached;

        var results = new List<Il2CppTypeRow>();
        var seen = new HashSet<long>();

        void Query(string ns, string name)
        {
            using var cmd = _connection.CreateCommand();
            cmd.CommandText =
                "SELECT id, image FROM types WHERE namespace = $ns AND (name = $name OR name LIKE $genPat ESCAPE '\\')";
            cmd.Parameters.AddWithValue("$ns", ns);
            cmd.Parameters.AddWithValue("$name", name);
            cmd.Parameters.AddWithValue("$genPat", EscapeLike(name) + "<%");
            using var r = cmd.ExecuteReader();
            while (r.Read())
            {
                var id = r.GetInt64(0);
                if (seen.Add(id))
                    results.Add(new Il2CppTypeRow(id, r.GetString(1)));
            }
        }

        for (var idx = stripped.LastIndexOf('.'); idx >= 0; idx = stripped.LastIndexOf('.', idx - 1))
        {
            Query(stripped[..idx], stripped[(idx + 1)..]);
            if (idx == 0)
                break;
        }

        Query("", stripped);
        _typeResolveCache[stripped] = results;
        return results;
    }

    public List<Il2CppNestedTypeRow> GetNestedTypes(long enclosingTypeId)
    {
        var nested = new List<Il2CppNestedTypeRow>();
        using var cmd = _connection.CreateCommand();
        cmd.CommandText = """
                          WITH RECURSIVE tree(id, namespace, name) AS (
                              SELECT id, namespace, name FROM types WHERE enclosing_type_id = $id
                              UNION ALL
                              SELECT t.id, t.namespace, t.name FROM types t JOIN tree ON t.enclosing_type_id = tree.id
                          )
                          SELECT id, namespace, name FROM tree
                          """;
        cmd.Parameters.AddWithValue("$id", enclosingTypeId);
        using var r = cmd.ExecuteReader();
        while (r.Read())
        {
            var tid = r.GetInt64(0);
            var ns = r.GetString(1);
            var name = r.GetString(2);
            var qualified = string.IsNullOrEmpty(ns) ? name : $"{ns}.{name}";
            nested.Add(new Il2CppNestedTypeRow(tid, TypeNameHelper.StripGenericArgs(qualified)));
        }

        return nested;
    }

    public List<Il2CppMethodRow> GetMethods(long typeId, bool includeRanges = false)
    {
        var rows = new List<Il2CppMethodRow>();
        using var cmd = _connection.CreateCommand();
        cmd.CommandText = includeRanges
            ? """
              SELECT m.name, m.is_static, m.is_private, m.param_count, m.rva, m.va, m.va_hex, fr.start_rva, fr.end_rva
              FROM methods m
              LEFT JOIN function_ranges fr ON m.rva IS NOT NULL AND fr.start_rva <= m.rva AND m.rva < fr.end_rva
              WHERE m.type_id = $tid
              """
            : "SELECT name, is_static, is_private, param_count, rva, va, va_hex, NULL, NULL FROM methods WHERE type_id = $tid";
        cmd.Parameters.AddWithValue("$tid", typeId);
        using var r = cmd.ExecuteReader();
        while (r.Read())
        {
            rows.Add(new Il2CppMethodRow(
                Name: r.GetString(0),
                IsStatic: r.GetInt32(1) != 0,
                IsPrivate: r.GetInt32(2) != 0,
                ParamCount: r.GetInt32(3),
                Rva: r.IsDBNull(4) ? null : r.GetInt64(4),
                Va: r.IsDBNull(5) ? null : r.GetInt64(5),
                VaHex: r.IsDBNull(6) ? null : r.GetString(6),
                RangeStartRva: r.IsDBNull(7) ? null : r.GetInt64(7),
                RangeEndRva: r.IsDBNull(8) ? null : r.GetInt64(8)));
        }

        return rows;
    }

    public List<Il2CppMethodRow> GetMethodsByName(long typeId, string methodName)
    {
        var rows = new List<Il2CppMethodRow>();
        using var cmd = _connection.CreateCommand();
        cmd.CommandText = """
                          SELECT name, is_static, is_private, param_count, rva, va, va_hex
                          FROM methods
                          WHERE type_id = $tid AND name = $name
                          """;
        cmd.Parameters.AddWithValue("$tid", typeId);
        cmd.Parameters.AddWithValue("$name", methodName);
        using var r = cmd.ExecuteReader();
        while (r.Read())
        {
            rows.Add(new Il2CppMethodRow(
                Name: r.GetString(0),
                IsStatic: r.GetInt32(1) != 0,
                IsPrivate: r.GetInt32(2) != 0,
                ParamCount: r.GetInt32(3),
                Rva: r.IsDBNull(4) ? null : r.GetInt64(4),
                Va: r.IsDBNull(5) ? null : r.GetInt64(5),
                VaHex: r.IsDBNull(6) ? null : r.GetString(6),
                RangeStartRva: null,
                RangeEndRva: null));
        }

        return rows;
    }

    public IReadOnlyList<Il2CppFieldRow> GetFields(long typeId)
    {
        if (_fieldsCache.TryGetValue(typeId, out var cached))
            return cached;

        var rows = new List<Il2CppFieldRow>();
        using var cmd = _connection.CreateCommand();
        cmd.CommandText =
            "SELECT name, type_name, offset, is_static, is_const, is_private, is_internal FROM fields WHERE type_id = $tid";
        cmd.Parameters.AddWithValue("$tid", typeId);
        using var r = cmd.ExecuteReader();
        while (r.Read())
        {
            int? offset = null;
            if (!r.IsDBNull(2))
            {
                var rawOff = r.GetInt64(2);
                if (rawOff is >= 0 and <= 0x100000)
                    offset = (int)rawOff;
            }

            rows.Add(new Il2CppFieldRow(
                Name: r.GetString(0),
                TypeName: r.IsDBNull(1) ? "" : r.GetString(1),
                Offset: offset,
                IsStatic: !r.IsDBNull(3) && r.GetInt32(3) != 0,
                IsConst: !r.IsDBNull(4) && r.GetInt32(4) != 0,
                IsPrivate: !r.IsDBNull(5) && r.GetInt32(5) != 0,
                IsInternal: !r.IsDBNull(6) && r.GetInt32(6) != 0));
        }

        _fieldsCache[typeId] = rows;
        return rows;
    }

    public HashSet<long> ResolveMethodVas(string fullType, string methodName)
    {
        var vas = new HashSet<long>();
        foreach (var typeRow in ResolveTypes(fullType))
        {
            foreach (var m in GetMethodsByName(typeRow.Id, methodName))
            {
                if (m.Va is { } v)
                    vas.Add(v);
            }
        }

        return vas;
    }

    public List<(long Va, string Name)> GetOpenGenericScriptMethods(string fullType)
    {
        var stripped = TypeNameHelper.StripGenericArgs(fullType);
        var rows = new List<(long Va, string Name)>();
        using var cmd = _connection.CreateCommand();
        cmd.CommandText = """
                          SELECT va, name
                          FROM script_methods
                          WHERE va IS NOT NULL
                            AND (instr(name, $genericPrefix) = 1
                                 OR instr(name, $nestedPrefix) = 1
                                 OR instr(name, $memberPrefix) = 1)
                          """;
        cmd.Parameters.AddWithValue("$genericPrefix", stripped + "<");
        cmd.Parameters.AddWithValue("$nestedPrefix", stripped + ".");
        cmd.Parameters.AddWithValue("$memberPrefix", stripped + "$$");
        using var r = cmd.ExecuteReader();
        while (r.Read())
            rows.Add((r.GetInt64(0), r.GetString(1)));
        return rows;
    }

    public HashSet<long> GetAllGenericMethodVas(string fullType)
    {
        var result = new HashSet<long>();
        using var cmd = _connection.CreateCommand();
        cmd.CommandText = "SELECT DISTINCT va FROM script_methods WHERE va IS NOT NULL AND name LIKE $pat ESCAPE '\\'";
        cmd.Parameters.AddWithValue("$pat", $"{EscapeLike(fullType)}$$%<%");
        using var r = cmd.ExecuteReader();
        while (r.Read())
            result.Add(r.GetInt64(0));
        return result;
    }

    public List<long> GetGenericMethodVas(string fullType, IEnumerable<string> methodNames, int limitPerMethod = 4)
    {
        var result = new List<long>();
        var seen = new HashSet<long>();
        foreach (var methodName in methodNames)
        {
            using var cmd = _connection.CreateCommand();
            cmd.CommandText =
                "SELECT DISTINCT va FROM script_methods WHERE va IS NOT NULL AND name LIKE $pat ESCAPE '\\' LIMIT $lim";
            cmd.Parameters.AddWithValue("$pat", $"{EscapeLike(fullType)}$${EscapeLike(methodName)}<%");
            cmd.Parameters.AddWithValue("$lim", limitPerMethod);
            using var r = cmd.ExecuteReader();
            while (r.Read())
            {
                var va = r.GetInt64(0);
                if (seen.Add(va))
                    result.Add(va);
            }
        }

        return result;
    }

    public List<Il2CppComdatAlias> GetComdatAliasesByVaHex(string vaHex)
    {
        var seen = new HashSet<Il2CppComdatAlias>();
        var rows = new List<Il2CppComdatAlias>();
        using (var cmd = _connection.CreateCommand())
        {
            cmd.CommandText = """
                              SELECT DISTINCT t.namespace, t.name, m.name
                              FROM methods m
                              JOIN types t ON t.id = m.type_id
                              WHERE m.va_hex = $vaHex
                              """;
            cmd.Parameters.AddWithValue("$vaHex", vaHex);
            using var r = cmd.ExecuteReader();
            while (r.Read())
            {
                var alias = new Il2CppComdatAlias(r.GetString(0), r.GetString(1), r.GetString(2));
                if (seen.Add(alias))
                    rows.Add(alias);
            }
        }

        if (TryParseVaHex(vaHex, out var va))
        {
            using var smCmd = _connection.CreateCommand();
            smCmd.CommandText = """
                                SELECT DISTINCT name
                                FROM script_methods
                                WHERE va = $va
                                """;
            smCmd.Parameters.AddWithValue("$va", va);
            using var smReader = smCmd.ExecuteReader();
            while (smReader.Read())
            {
                if (!Il2CppNameHelper.TryParseNativeMethodName(smReader.GetString(0), out var fullType, out var methodName))
                    continue;

                var lastDot = fullType.LastIndexOf('.');
                var ns = lastDot > 0 ? fullType[..lastDot] : "";
                var typeName = lastDot > 0 ? fullType[(lastDot + 1)..] : fullType;
                var alias = new Il2CppComdatAlias(ns, typeName, methodName);
                if (seen.Add(alias))
                    rows.Add(alias);
            }
        }

        return rows;
    }

    public List<string> GetScriptMethodVaHexes(string fullType, string methodName, int limit = 8)
    {
        var strippedType = TypeNameHelper.StripGenericArgs(fullType);
        var exact = $"{strippedType}$${methodName}";
        var genericPrefix = $"{exact}<";
        var genericEnd = $"{exact}="; // ASCII '<' (60) + 1 == '=' (61)

        var result = new List<string>();
        using var cmd = _connection.CreateCommand();
        cmd.CommandText = """
                          SELECT DISTINCT va_hex
                          FROM script_methods
                          WHERE va_hex IS NOT NULL
                            AND (name = $exact OR (name >= $genStart AND name < $genEnd))
                          LIMIT $lim
                          """;
        cmd.Parameters.AddWithValue("$exact", exact);
        cmd.Parameters.AddWithValue("$genStart", genericPrefix);
        cmd.Parameters.AddWithValue("$genEnd", genericEnd);
        cmd.Parameters.AddWithValue("$lim", limit);
        using var r = cmd.ExecuteReader();
        while (r.Read())
            result.Add(r.GetString(0));
        return result;
    }

    private static bool TryParseVaHex(string vaHex, out long va)
    {
        var span = vaHex.AsSpan().Trim();
        if (span.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
            span = span[2..];
        return long.TryParse(span, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out va);
    }

    public List<long> GetDistinctMethodVas(long typeId)
    {
        var vas = new List<long>();
        using var cmd = _connection.CreateCommand();
        cmd.CommandText = "SELECT DISTINCT va FROM methods WHERE type_id = $tid AND va IS NOT NULL";
        cmd.Parameters.AddWithValue("$tid", typeId);
        using var r = cmd.ExecuteReader();
        while (r.Read())
            vas.Add(r.GetInt64(0));
        return vas;
    }
}

public static class Il2CppNameHelper
{
    public static bool TryParseNativeMethodName(string rawName, out string typeName, out string methodName)
    {
        var sep = rawName.IndexOf("$$", StringComparison.Ordinal);
        if (sep <= 0)
        {
            typeName = "";
            methodName = "";
            return false;
        }

        typeName = TypeNameHelper.StripGenericArgs(rawName[..sep]);
        methodName = TypeNameHelper.StripGenericArgs(rawName[(sep + 2)..]);

        // Strip IDA collision address suffixes such as Foo$$Bar_6447405072
        var us = methodName.LastIndexOf('_');
        if (us > 0 && long.TryParse(methodName[(us + 1)..], out _))
            methodName = methodName[..us];

        return true;
    }

    public static string MangleIl2CppName(string fullName) =>
        fullName.Replace('.', '_').Replace('+', '_');
}
