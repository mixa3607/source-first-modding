using Microsoft.Data.Sqlite;

namespace Sfm.Tools.Commands.Reconstruction.Verification;

internal readonly record struct Il2CppTypeRow(long Id, string Image, string Kind);

internal readonly record struct Il2CppNestedTypeRow(long Id, string QualifiedName);

internal readonly record struct Il2CppFieldRow(
    string Name,
    string TypeName,
    string Declaration,
    int? Offset,
    bool IsStatic,
    bool IsConst,
    int DumpLine);

internal readonly record struct Il2CppDumpMethodRow(
    string Declaration,
    long? Rva,
    long? Va,
    string? VaHex,
    long? RangeStartRva,
    long? RangeEndRva);

internal readonly record struct Il2CppMethodDeclInfo(string Name, bool IsStatic, int ParamCount);

internal readonly record struct Il2CppComdatAlias(string Namespace, string TypeName, string Declaration);

internal readonly record struct Il2CppAssemblyTypeSummary(
    string Namespace,
    string Name,
    string Kind,
    int RvaMethodCount);

internal sealed class Il2CppIndex : IDisposable
{
    private static readonly string[] RequiredTables =
    [
        "types",
        "fields",
        "dump_methods",
        "script_methods",
        "function_ranges",
    ];

    private readonly SqliteConnection _connection;
    private readonly Dictionary<string, IReadOnlyList<Il2CppTypeRow>> _typeResolveCache = new(StringComparer.Ordinal);
    private readonly Dictionary<long, IReadOnlyList<Il2CppFieldRow>> _fieldsCache = new();

    public string DatabasePath { get; }

    public Il2CppIndex(string dbPath)
    {
        DatabasePath = dbPath;
        _connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = dbPath,
            Mode = SqliteOpenMode.ReadOnly,
        }.ToString());
        _connection.Open();
        ValidateSchema();
    }

    public void Dispose() => _connection.Dispose();

    public static string EscapeLike(string literal) =>
        literal
            .Replace("\\", "\\\\", StringComparison.Ordinal)
            .Replace("%", "\\%", StringComparison.Ordinal)
            .Replace("_", "\\_", StringComparison.Ordinal);

    public static Il2CppMethodDeclInfo? ParseDumpMethodDeclaration(string decl)
    {
        var open = decl.IndexOf('(');
        var close = decl.LastIndexOf(')');
        if (open <= 0 || close < open)
            return null;

        var isStatic = decl.Contains(" static ", StringComparison.Ordinal) ||
                       decl.StartsWith("static ", StringComparison.Ordinal);

        var prefix = decl[..open].Trim();
        var space = prefix.LastIndexOf(' ');
        var name = space >= 0 ? prefix[(space + 1)..] : prefix;

        // Preserve explicit interface generic dots (e.g. IFoo<T>.Bar<U> -> IFoo<T>.Bar)
        var lastDot = name.LastIndexOf('.');
        var genSearchStart = lastDot >= 0 ? lastDot + 1 : 0;
        var gen = name.IndexOf('<', genSearchStart);
        if (gen > genSearchStart)
            name = name[..gen];

        if (name == ".cctor")
            isStatic = true;

        var args = decl[(open + 1)..close].Trim();
        int paramCount;
        if (string.IsNullOrEmpty(args))
        {
            paramCount = 0;
        }
        else
        {
            var depth = 0;
            paramCount = 1;
            foreach (var c in args)
            {
                if (c is '<' or '(' or '[') depth++;
                else if (c is '>' or ')' or ']') depth--;
                else if (c == ',' && depth == 0) paramCount++;
            }
        }

        return new Il2CppMethodDeclInfo(name, isStatic, paramCount);
    }

    public long FindRequiredTypeId(string fullType, string assembly = "Assembly-CSharp")
    {
        var row = FindExactAssemblyType(fullType, assembly);
        return row?.Id
               ?? throw new InvalidDataException($"Type '{fullType}' not found in {assembly} metadata.");
    }

    public Il2CppTypeRow? FindExactAssemblyType(string fullType, string assembly = "Assembly-CSharp")
    {
        var dot = fullType.LastIndexOf('.');
        var ns = dot >= 0 ? fullType[..dot] : "";
        var name = dot >= 0 ? fullType[(dot + 1)..] : fullType;
        var image = $"{assembly}.dll";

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
                          SELECT t.namespace, t.name, t.kind,
                                 COUNT(CASE WHEN m.rva IS NOT NULL AND m.rva > 0 THEN 1 END)
                          FROM types t
                          LEFT JOIN dump_methods m ON m.type_id = t.id
                          WHERE t.image = $image
                          GROUP BY t.id
                          """;
        cmd.Parameters.AddWithValue("$image", image);

        var rows = new List<Il2CppAssemblyTypeSummary>();
        using var r = cmd.ExecuteReader();
        while (r.Read())
        {
            rows.Add(new Il2CppAssemblyTypeSummary(
                r.GetString(0),
                r.GetString(1),
                r.GetString(2),
                r.GetInt32(3)));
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

        // Try top-level and nested splits (e.g. "UniHumanoid.HandPoseModifier.HandPose" ->
        // ("UniHumanoid", "HandPoseModifier.HandPose") and Il2CppDumper's unnamespaced ("", "HandPoseModifier.HandPose")).
        for (var idx = stripped.LastIndexOf('.'); idx >= 0; idx = stripped.LastIndexOf('.', idx - 1))
        {
            var ns = stripped[..idx];
            var suffix = stripped[(idx + 1)..];
            Query(ns, suffix);
            if (suffix.Contains('.'))
                Query("", suffix);
            if (idx == 0)
                break;
        }

        Query("", stripped);
        _typeResolveCache[stripped] = results;
        return results;
    }

    public List<Il2CppNestedTypeRow> GetNestedTypes(long enclosingTypeId)
    {
        // Il2CppDumper emits unnamespaced nested declarations directly before the enclosing type.
        // A few other nested declarations carry a namespace or the full enclosing name instead.
        var nested = new List<Il2CppNestedTypeRow>();
        using var cmd = _connection.CreateCommand();
        cmd.CommandText = """
                          WITH target AS (
                              SELECT id, image, namespace, name FROM types WHERE id = $id
                          ), boundary AS (
                              SELECT max(t.id) AS id FROM types t, target
                              WHERE t.image = target.image AND t.id < target.id
                                  AND (t.namespace != '' OR instr(t.name, target.name || '.') != 1)
                          )
                          SELECT t.id, t.namespace, t.name, target.namespace
                          FROM target, boundary, types t
                          WHERE t.image = target.image AND t.id != target.id AND (
                              (t.namespace = '' AND t.id > coalesce(boundary.id, 0) AND t.id < target.id
                                  AND instr(t.name, target.name || '.') = 1)
                              OR (t.namespace = target.namespace AND instr(t.name, target.name || '.') = 1)
                              OR (t.namespace = '' AND target.namespace != ''
                                  AND instr(t.name, target.namespace || '.' || target.name || '.') = 1)
                          )
                          """;
        cmd.Parameters.AddWithValue("$id", enclosingTypeId);
        using var r = cmd.ExecuteReader();
        while (r.Read())
        {
            var tid = r.GetInt64(0);
            var ns = r.GetString(1);
            var name = r.GetString(2);
            var outerNs = r.GetString(3);
            var effectiveNs = string.IsNullOrEmpty(ns) ? outerNs : ns;
            var qualified = string.IsNullOrEmpty(effectiveNs) || name.StartsWith(effectiveNs + ".", StringComparison.Ordinal)
                ? name
                : $"{effectiveNs}.{name}";
            nested.Add(new Il2CppNestedTypeRow(tid, TypeNameHelper.StripGenericArgs(qualified)));
        }

        return nested;
    }

    public List<Il2CppDumpMethodRow> GetDumpMethods(long typeId, bool includeRanges = false)
    {
        var rows = new List<Il2CppDumpMethodRow>();
        using var cmd = _connection.CreateCommand();
        cmd.CommandText = includeRanges
            ? """
              SELECT dm.declaration, dm.rva, dm.va, dm.va_hex, fr.start_rva, fr.end_rva
              FROM dump_methods dm
              LEFT JOIN function_ranges fr ON dm.rva IS NOT NULL AND fr.start_rva <= dm.rva AND dm.rva < fr.end_rva
              WHERE dm.type_id = $tid
              """
            : "SELECT declaration, rva, va, va_hex, NULL, NULL FROM dump_methods WHERE type_id = $tid";
        cmd.Parameters.AddWithValue("$tid", typeId);
        using var r = cmd.ExecuteReader();
        while (r.Read())
        {
            rows.Add(new Il2CppDumpMethodRow(
                Declaration: r.GetString(0),
                Rva: r.IsDBNull(1) ? null : r.GetInt64(1),
                Va: r.IsDBNull(2) ? null : r.GetInt64(2),
                VaHex: r.IsDBNull(3) ? null : r.GetString(3),
                RangeStartRva: r.IsDBNull(4) ? null : r.GetInt64(4),
                RangeEndRva: r.IsDBNull(5) ? null : r.GetInt64(5)));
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
            "SELECT name, type_name, declaration, offset, is_static, is_const, dump_line FROM fields WHERE type_id = $tid";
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
                DumpLine: r.IsDBNull(6) ? 0 : r.GetInt32(6)));
        }

        _fieldsCache[typeId] = rows;
        return rows;
    }

    public HashSet<long> ResolveMethodVas(string fullType, string methodName)
    {
        var vas = new HashSet<long>();
        var shortName = fullType.Contains('.') ? fullType[(fullType.LastIndexOf('.') + 1)..] : fullType;
        foreach (var typeRow in ResolveTypes(fullType))
        {
            var rows = GetDumpMethodsByName(
                typeRow.Id,
                methodName,
                ctorShortName: methodName == ".ctor" ? shortName : null);
            foreach (var (_, va, _) in rows)
            {
                if (va is { } v)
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

    public List<(string Declaration, long? Va, string? VaHex)> GetDumpMethodsByName(
        long typeId,
        string methodName,
        string? ctorShortName = null)
    {
        var rows = new List<(string Declaration, long? Va, string? VaHex)>();
        using var cmd = _connection.CreateCommand();
        if (ctorShortName is not null)
        {
            cmd.CommandText = """
                              SELECT declaration, va, va_hex
                              FROM dump_methods
                              WHERE type_id = $tid
                                AND (declaration LIKE '% .ctor(%' OR declaration LIKE $pat ESCAPE '\')
                              """;
            cmd.Parameters.AddWithValue("$tid", typeId);
            cmd.Parameters.AddWithValue("$pat", $"% {EscapeLike(ctorShortName)}(%");
        }
        else
        {
            var escaped = EscapeLike(methodName);
            cmd.CommandText = """
                              SELECT declaration, va, va_hex
                              FROM dump_methods
                              WHERE type_id = $tid
                                AND (declaration LIKE $pat1 ESCAPE '\' OR declaration LIKE $pat2 ESCAPE '\')
                              """;
            cmd.Parameters.AddWithValue("$tid", typeId);
            cmd.Parameters.AddWithValue("$pat1", $"% {escaped}(%");
            cmd.Parameters.AddWithValue("$pat2", $"% {escaped}<%");
        }

        using var r = cmd.ExecuteReader();
        while (r.Read())
        {
            rows.Add((
                r.GetString(0),
                r.IsDBNull(1) ? null : r.GetInt64(1),
                r.IsDBNull(2) ? null : r.GetString(2)));
        }

        return rows;
    }

    public List<Il2CppComdatAlias> GetComdatAliasesByVaHex(string vaHex)
    {
        var rows = new List<Il2CppComdatAlias>();
        using var cmd = _connection.CreateCommand();
        cmd.CommandText = """
                          SELECT DISTINCT t.namespace, t.name, dm.declaration
                          FROM dump_methods dm
                          JOIN types t ON t.id = dm.type_id
                          WHERE dm.va_hex = $vaHex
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
        cmd.CommandText = "SELECT DISTINCT va FROM dump_methods WHERE type_id = $tid AND va IS NOT NULL";
        cmd.Parameters.AddWithValue("$tid", typeId);
        using var r = cmd.ExecuteReader();
        while (r.Read())
            vas.Add(r.GetInt64(0));
        return vas;
    }

    private void ValidateSchema()
    {
        var present = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        using var cmd = _connection.CreateCommand();
        cmd.CommandText = "SELECT name FROM sqlite_master WHERE type = 'table'";
        using var r = cmd.ExecuteReader();
        while (r.Read())
            present.Add(r.GetString(0));

        var missing = RequiredTables.Where(t => !present.Contains(t)).ToList();
        if (missing.Count > 0)
        {
            throw new InvalidDataException(
                $"Invalid il2cpp.sqlite schema at '{DatabasePath}': missing table(s): {string.Join(", ", missing)}.");
        }
    }
}
