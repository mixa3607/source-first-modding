using Microsoft.Data.Sqlite;
using Sfm.Tools.Services.Roslyn;

namespace Sfm.Tools.Services.Il2Cpp;

public readonly record struct Il2CppTypeRow(long Id, string Image, string Kind);

public readonly record struct Il2CppNestedTypeRow(long Id, string QualifiedName);

public readonly record struct Il2CppFieldRow(
    string Name,
    string TypeName,
    string Declaration,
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
    string Declaration,
    long? Rva,
    long? Va,
    string? VaHex,
    long? RangeStartRva,
    long? RangeEndRva);

public readonly record struct Il2CppComdatAlias(
    string Namespace,
    string TypeName,
    string MethodName);

public readonly record struct Il2CppAssemblyTypeSummary(
    long Id,
    long? EnclosingTypeId,
    string Namespace,
    string Name,
    string Kind,
    int RvaMethodCount);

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
        cmd.CommandText = "SELECT id, image, kind FROM types WHERE image = $image AND namespace = $ns AND name = $name LIMIT 1";
        cmd.Parameters.AddWithValue("$image", image);
        cmd.Parameters.AddWithValue("$ns", ns);
        cmd.Parameters.AddWithValue("$name", name);
        using var r = cmd.ExecuteReader();
        return r.Read() ? new Il2CppTypeRow(r.GetInt64(0), r.GetString(1), r.GetString(2)) : null;
    }

    public List<Il2CppAssemblyTypeSummary> GetAssemblyTypeSummaries(string assembly = "Assembly-CSharp")
    {
        var image = assembly.EndsWith(".dll", StringComparison.OrdinalIgnoreCase)
            ? assembly
            : $"{assembly}.dll";

        using var cmd = _connection.CreateCommand();
        cmd.CommandText = """
                          SELECT t.id, t.enclosing_type_id, t.namespace, t.name, t.kind,
                                 COUNT(CASE WHEN m.rva IS NOT NULL AND m.rva > 0 THEN 1 END)
                          FROM types t
                          LEFT JOIN methods m ON m.type_id = t.id
                          WHERE t.image = $image
                          GROUP BY t.id
                          """;
        cmd.Parameters.AddWithValue("$image", image);

        var rows = new List<Il2CppAssemblyTypeSummary>();
        using var r = cmd.ExecuteReader();
        while (r.Read())
        {
            rows.Add(new Il2CppAssemblyTypeSummary(
                r.GetInt64(0),
                r.IsDBNull(1) ? null : r.GetInt64(1),
                r.GetString(2),
                r.GetString(3),
                r.GetString(4),
                r.GetInt32(5)));
        }

        return rows;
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
                "SELECT id, image, kind FROM types WHERE namespace = $ns AND (name = $name OR name LIKE $genPat ESCAPE '\\')";
            cmd.Parameters.AddWithValue("$ns", ns);
            cmd.Parameters.AddWithValue("$name", name);
            cmd.Parameters.AddWithValue("$genPat", EscapeLike(name) + "<%");
            using var r = cmd.ExecuteReader();
            while (r.Read())
            {
                var id = r.GetInt64(0);
                if (seen.Add(id))
                    results.Add(new Il2CppTypeRow(id, r.GetString(1), r.GetString(2)));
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
              SELECT m.name, m.is_static, m.is_private, m.param_count, m.declaration, m.rva, m.va, m.va_hex, fr.start_rva, fr.end_rva
              FROM methods m
              LEFT JOIN function_ranges fr ON m.rva IS NOT NULL AND fr.start_rva <= m.rva AND m.rva < fr.end_rva
              WHERE m.type_id = $tid
              """
            : "SELECT name, is_static, is_private, param_count, declaration, rva, va, va_hex, NULL, NULL FROM methods WHERE type_id = $tid";
        cmd.Parameters.AddWithValue("$tid", typeId);
        using var r = cmd.ExecuteReader();
        while (r.Read())
        {
            rows.Add(new Il2CppMethodRow(
                Name: r.GetString(0),
                IsStatic: r.GetInt32(1) != 0,
                IsPrivate: r.GetInt32(2) != 0,
                ParamCount: r.GetInt32(3),
                Declaration: r.GetString(4),
                Rva: r.IsDBNull(5) ? null : r.GetInt64(5),
                Va: r.IsDBNull(6) ? null : r.GetInt64(6),
                VaHex: r.IsDBNull(7) ? null : r.GetString(7),
                RangeStartRva: r.IsDBNull(8) ? null : r.GetInt64(8),
                RangeEndRva: r.IsDBNull(9) ? null : r.GetInt64(9)));
        }

        return rows;
    }

    public List<Il2CppMethodRow> GetMethodsByName(long typeId, string methodName)
    {
        var rows = new List<Il2CppMethodRow>();
        using var cmd = _connection.CreateCommand();
        cmd.CommandText = """
                          SELECT name, is_static, is_private, param_count, declaration, rva, va, va_hex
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
                Declaration: r.GetString(4),
                Rva: r.IsDBNull(5) ? null : r.GetInt64(5),
                Va: r.IsDBNull(6) ? null : r.GetInt64(6),
                VaHex: r.IsDBNull(7) ? null : r.GetString(7),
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
            "SELECT name, type_name, declaration, offset, is_static, is_const, is_private, is_internal FROM fields WHERE type_id = $tid";
        cmd.Parameters.AddWithValue("$tid", typeId);
        using var r = cmd.ExecuteReader();
        while (r.Read())
        {
            int? offset = null;
            if (!r.IsDBNull(3))
            {
                var rawOff = r.GetInt64(3);
                if (rawOff is >= 0 and <= 0x100000)
                    offset = (int)rawOff;
            }

            rows.Add(new Il2CppFieldRow(
                Name: r.GetString(0),
                TypeName: r.IsDBNull(1) ? "" : r.GetString(1),
                Declaration: r.IsDBNull(2) ? "" : r.GetString(2),
                Offset: offset,
                IsStatic: !r.IsDBNull(4) && r.GetInt32(4) != 0,
                IsConst: !r.IsDBNull(5) && r.GetInt32(5) != 0,
                IsPrivate: !r.IsDBNull(6) && r.GetInt32(6) != 0,
                IsInternal: !r.IsDBNull(7) && r.GetInt32(7) != 0));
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
        var rows = new List<Il2CppComdatAlias>();
        using var cmd = _connection.CreateCommand();
        cmd.CommandText = """
                          SELECT DISTINCT t.namespace, t.name, m.name
                          FROM methods m
                          JOIN types t ON t.id = m.type_id
                          WHERE m.va_hex = $vaHex
                          """;
        cmd.Parameters.AddWithValue("$vaHex", vaHex);
        using var r = cmd.ExecuteReader();
        while (r.Read())
            rows.Add(new Il2CppComdatAlias(r.GetString(0), r.GetString(1), r.GetString(2)));
        return rows;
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
