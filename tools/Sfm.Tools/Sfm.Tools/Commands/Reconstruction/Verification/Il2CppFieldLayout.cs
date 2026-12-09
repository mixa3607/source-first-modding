using System.Text.RegularExpressions;
using Microsoft.CodeAnalysis;
using Microsoft.Data.Sqlite;

namespace Sfm.Tools.Commands.Reconstruction.Verification;

internal sealed record Il2CppFieldSlot(
    string Name,
    string LogicalName,
    bool IsBackingField,
    bool IsCompilerGenerated,
    bool IsExternalInaccessible,
    bool CanRead,
    bool CanWrite,
    int Offset,
    int Size,
    bool IsStatic,
    string DeclaringFullType)
{
    public int EndOffset => Offset + Size;
}

internal sealed record NativeMethodBinding(
    string DeclaringFullType,
    string MethodName,
    bool IsStatic,
    int? ParamCount);

internal sealed partial class Il2CppFieldLayout
{
    private readonly SqliteConnection _con;
    private readonly string _assembly;
    private readonly string _assemblyImage;
    private readonly Dictionary<long, List<RawFieldRow>> _fieldsByTypeId = new();
    private readonly Dictionary<string, int> _structSizeCache = new(StringComparer.Ordinal);
    private readonly Dictionary<string, (long Id, string Image, string Kind)?> _typeLookupCache = new(StringComparer.Ordinal);

    private sealed record RawFieldRow(string Name, string TypeName, int Offset, bool IsStatic, bool IsConst);

    public Il2CppFieldLayout(SqliteConnection con, string assembly = "Assembly-CSharp")
    {
        _con = con;
        _assembly = assembly;
        _assemblyImage = $"{assembly}.dll";
    }

    public Dictionary<long, List<NativeMethodBinding>> LoadMethodBindings(string fullType)
    {
        var result = new Dictionary<long, List<NativeMethodBinding>>();
        var targetType = FindAssemblyCSharpType(fullType);
        if (targetType is not null)
        {
            var typeIds = new List<(long Id, string FullName)> { (targetType.Value.Id, TypeNameHelper.StripGenericArgs(fullType)), };

            // Include nested types (same boundary logic as ContractVerifier.AddNestedNativeAddresses)
            using (var cmd = _con.CreateCommand())
            {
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
                cmd.Parameters.AddWithValue("$id", targetType.Value.Id);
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
                    typeIds.Add((tid, TypeNameHelper.StripGenericArgs(qualified)));
                }
            }

            foreach (var (tid, declFull) in typeIds)
            {
                using var cmd = _con.CreateCommand();
                cmd.CommandText = "SELECT va, declaration FROM dump_methods WHERE type_id = $tid AND va IS NOT NULL";
                cmd.Parameters.AddWithValue("$tid", tid);
                using var r = cmd.ExecuteReader();
                while (r.Read())
                {
                    var va = r.GetInt64(0);
                    var decl = r.GetString(1);
                    if (ParseDumpMethodDecl(decl) is { } parsed)
                    {
                        AddBinding(result, va, new NativeMethodBinding(declFull, parsed.Name, parsed.IsStatic, parsed.ParamCount));
                    }
                }
            }
        }

        // Fallback for open generic types or non-generic types with only generic methods in script_methods
        if (result.Count == 0)
        {
            var stripped = TypeNameHelper.StripGenericArgs(fullType);
            using var cmd = _con.CreateCommand();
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
            {
                var va = r.GetInt64(0);
                var sname = r.GetString(1);
                var sep = sname.IndexOf("$$", StringComparison.Ordinal);
                if (sep <= 0) continue;
                var declFull = TypeNameHelper.StripGenericArgs(sname[..sep]);
                var mName = TypeNameHelper.StripGenericArgs(sname[(sep + 2)..]);
                AddBinding(result, va, new NativeMethodBinding(declFull, mName, mName == ".cctor", null));
            }
        }

        return result;
    }

    public HashSet<long> LoadBaseMethodVas(INamedTypeSymbol targetSymbol, string shadowedFullName, string strippedTarget)
    {
        var vas = new HashSet<long>();
        for (var bt = targetSymbol.BaseType; bt is not null && bt.SpecialType != SpecialType.System_Object; bt = bt.BaseType)
        {
            var asm = bt.ContainingAssembly?.Name;
            if (!string.Equals(asm, _assembly, StringComparison.OrdinalIgnoreCase) &&
                !string.Equals(asm, "ReconstructCandidate", StringComparison.OrdinalIgnoreCase))
            {
                break;
            }

            var btFull = NormalizeTypeFull(bt, shadowedFullName, strippedTarget);
            var typeRec = LookupType(btFull, _assemblyImage);
            if (typeRec is null) continue;

            using var cmd = _con.CreateCommand();
            cmd.CommandText = "SELECT DISTINCT va FROM dump_methods WHERE type_id = $tid AND va IS NOT NULL";
            cmd.Parameters.AddWithValue("$tid", typeRec.Value.Id);
            using var r = cmd.ExecuteReader();
            while (r.Read())
                vas.Add(r.GetInt64(0));
        }

        return vas;
    }

    public List<Il2CppFieldSlot> BuildInstanceLayout(INamedTypeSymbol sym, string shadowedFullName, string strippedTarget)
    {
        var rawEntries = new List<(RawFieldRow Raw, string DeclaringFull, string Image, IFieldSymbol? RoslynField, INamedTypeSymbol DeclaringSym)>();
        var seen = new HashSet<(int Offset, string Name)>();

        for (var cur = sym; cur is not null && cur.SpecialType != SpecialType.System_Object; cur = cur.BaseType)
        {
            var declFull = NormalizeTypeFull(cur, shadowedFullName, strippedTarget);
            var preferImage = cur.ContainingAssembly?.Name is { Length: > 0 } an
                ? (string.Equals(an, "ReconstructCandidate", StringComparison.Ordinal) ? _assemblyImage : an + ".dll")
                : null;
            var typeRec = LookupType(declFull, preferImage);
            if (typeRec is null) continue;

            var roslynFields = cur.GetMembers().OfType<IFieldSymbol>()
                .GroupBy(f => f.Name, StringComparer.Ordinal)
                .ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);

            foreach (var rf in LoadRawFields(typeRec.Value.Id))
            {
                if (rf.IsStatic || rf.IsConst) continue;
                if (!seen.Add((rf.Offset, rf.Name))) continue;
                roslynFields.TryGetValue(rf.Name, out var rField);
                rawEntries.Add((rf, declFull, typeRec.Value.Image, rField, cur));
            }
        }

        return FinalizeLayout(rawEntries, sym, isStatic: false);
    }

    public List<Il2CppFieldSlot> BuildStaticLayout(INamedTypeSymbol sym, string shadowedFullName, string strippedTarget)
    {
        var declFull = NormalizeTypeFull(sym, shadowedFullName, strippedTarget);
        var preferImage = sym.ContainingAssembly?.Name is { Length: > 0 } an
            ? (string.Equals(an, "ReconstructCandidate", StringComparison.Ordinal) ? _assemblyImage : an + ".dll")
            : null;
        var typeRec = LookupType(declFull, preferImage);
        if (typeRec is null) return [];

        var roslynFields = sym.GetMembers().OfType<IFieldSymbol>()
            .Where(f => f.IsStatic)
            .GroupBy(f => f.Name, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);

        var rawEntries = LoadRawFields(typeRec.Value.Id)
            .Where(rf => rf.IsStatic && !rf.IsConst)
            .Select(rf =>
            {
                roslynFields.TryGetValue(rf.Name, out var rField);
                return (rf, declFull, typeRec.Value.Image, rField, sym);
            })
            .ToList();

        return FinalizeLayout(rawEntries, sym, isStatic: true);
    }

    public static List<Il2CppFieldSlot> ResolveOverlappingFields(
        IReadOnlyList<Il2CppFieldSlot> layout, int offset, int size)
    {
        var end = offset + Math.Max(size, 1);
        var hits = new List<Il2CppFieldSlot>();
        foreach (var f in layout)
        {
            if (f.Offset < end && f.EndOffset > offset)
                hits.Add(f);
        }

        return hits;
    }

    public static string NormalizeTypeFull(INamedTypeSymbol type, string shadowedFullName, string strippedTarget)
    {
        var raw = FormatSymbolFull(type);
        if (string.Equals(raw, shadowedFullName, StringComparison.Ordinal))
            return strippedTarget;
        if (raw.StartsWith(shadowedFullName + ".", StringComparison.Ordinal))
            return strippedTarget + raw[shadowedFullName.Length..];
        return raw;
    }

    public static string FormatSymbolFull(INamedTypeSymbol type)
    {
        var parts = new Stack<string>();
        for (var cur = type; cur is not null; cur = cur.ContainingType)
            parts.Push(cur.Name);
        var joined = string.Join('.', parts);
        var ns = type.ContainingNamespace is { IsGlobalNamespace: false, } cns ? cns.ToDisplayString() : "";
        return string.IsNullOrEmpty(ns) ? joined : $"{ns}.{joined}";
    }

    public static string MangleIl2CppName(string fullName) =>
        fullName.Replace('.', '_').Replace('+', '_');

    public static bool IsStructReturnedByHiddenPtr(ITypeSymbol? returnType)
    {
        if (returnType is null || !returnType.IsValueType)
            return false;
        if (returnType.TypeKind == TypeKind.Enum)
            return false;
        if (PrimitiveSize(returnType.SpecialType) is not null)
            return false;
        // On Windows x64 ABI, structs of size > 8 (or non-power-of-two, e.g. Vector3 = 12B) use hidden retstr in RCX.
        var name = returnType is INamedTypeSymbol nts ? nts.Name : returnType.Name;
        if (KnownStructSize(name) is { } ksz)
            return ksz is not (1 or 2 or 4 or 8);
        // Any other user/Unity struct: conservatively treat as potentially > 8B if it has > 2 fields or any ref/struct field
        if (returnType is INamedTypeSymbol structSym)
        {
            var instFields = structSym.GetMembers().OfType<IFieldSymbol>().Where(f => !f.IsStatic && !f.IsConst).ToList();
            var totalBytes = 0;
            foreach (var f in instFields)
                totalBytes += f.Type.IsReferenceType ? 8 : (PrimitiveSize(f.Type.SpecialType) ?? KnownStructSize(f.Type.Name) ?? 8);
            return totalBytes > 8 || totalBytes is 3 or 5 or 6 or 7;
        }

        return false;
    }

    private List<Il2CppFieldSlot> FinalizeLayout(
        List<(RawFieldRow Raw, string DeclaringFull, string Image, IFieldSymbol? RoslynField, INamedTypeSymbol DeclaringSym)> entries,
        INamedTypeSymbol ownerSym,
        bool isStatic)
    {
        entries.Sort((a, b) => a.Raw.Offset.CompareTo(b.Raw.Offset));
        var result = new List<Il2CppFieldSlot>(entries.Count);
        for (var i = 0; i < entries.Count; i++)
        {
            var (rf, declFull, image, rField, declSym) = entries[i];
            var estSize = EstimateFieldSize(rf.TypeName, rField?.Type);
            for (var j = i + 1; j < entries.Count; j++)
            {
                if (entries[j].Raw.Offset > rf.Offset)
                {
                    var gap = entries[j].Raw.Offset - rf.Offset;
                    if (estSize > gap) estSize = gap;
                    break;
                }
            }

            if (estSize <= 0) estSize = 1;

            var backingMatch = BackingFieldRegex().Match(rf.Name);
            var isBacking = backingMatch.Success;
            var logicalName = isBacking ? backingMatch.Groups[1].Value : rf.Name;
            var isCompilerGen = !isBacking && (rf.Name.StartsWith('<') || rf.Name.StartsWith('$') || rf.Name.StartsWith("CS$<>", StringComparison.Ordinal));
            var isExternal = !string.Equals(image, _assemblyImage, StringComparison.OrdinalIgnoreCase);
            var isExternalInaccessible = isExternal && (
                rField is null
                    ? rf.TypeName.StartsWith("private ", StringComparison.Ordinal) ||
                      rf.TypeName.StartsWith("internal ", StringComparison.Ordinal)
                    : rField.DeclaredAccessibility is Accessibility.Private or Accessibility.Internal);

            var canRead = true;
            var canWrite = true;
            var isFromBase = !SymbolEqualityComparer.Default.Equals(declSym, ownerSym) && !IsNestedInside(ownerSym, declSym);
            if (isFromBase)
            {
                if (isBacking)
                {
                    var prop = declSym.GetMembers(logicalName).OfType<IPropertySymbol>().FirstOrDefault();
                    if (prop is not null)
                    {
                        if (prop.GetMethod is null || prop.GetMethod.DeclaredAccessibility == Accessibility.Private)
                            canRead = false;
                        if (prop.SetMethod is null || prop.SetMethod.DeclaredAccessibility == Accessibility.Private)
                            canWrite = false;
                    }
                    else
                    {
                        canRead = false;
                        canWrite = false;
                    }
                }
                else
                {
                    var isPrivate = rField is not null
                        ? rField.DeclaredAccessibility == Accessibility.Private
                        : rf.TypeName.StartsWith("private ", StringComparison.Ordinal);
                    if (isPrivate)
                    {
                        canRead = false;
                        canWrite = false;
                    }
                }
            }

            result.Add(new Il2CppFieldSlot(
                rf.Name,
                logicalName,
                isBacking,
                isCompilerGen,
                isExternalInaccessible,
                canRead,
                canWrite,
                rf.Offset,
                estSize,
                isStatic,
                declFull));
        }

        return result;
    }

    private static bool IsNestedInside(INamedTypeSymbol candidate, INamedTypeSymbol container)
    {
        for (var cur = candidate.ContainingType; cur is not null; cur = cur.ContainingType)
        {
            if (SymbolEqualityComparer.Default.Equals(cur.OriginalDefinition, container.OriginalDefinition))
                return true;
        }

        return false;
    }

    private int EstimateFieldSize(string rawTypeDecl, ITypeSymbol? roslynType)
    {
        if (roslynType is not null)
        {
            if (roslynType.IsReferenceType) return 8;
            if (roslynType.TypeKind == TypeKind.Enum)
            {
                var underlying = (roslynType as INamedTypeSymbol)?.EnumUnderlyingType;
                return PrimitiveSize(underlying?.SpecialType) ?? 4;
            }

            if (PrimitiveSize(roslynType.SpecialType) is { } ps) return ps;
            if (KnownStructSize(roslynType.Name) is { } ks) return ks;
            if (roslynType is INamedTypeSymbol nts && nts.TypeKind == TypeKind.Struct)
            {
                var full = FormatSymbolFull(nts);
                if (LookupType(full, null) is { } rec)
                    return ComputeStructSize(rec.Id, full, 0);
            }
        }

        var clean = ExtractTypeFromFieldDecl(rawTypeDecl);
        if (clean.EndsWith("[]", StringComparison.Ordinal) || clean.Contains('<')) return 8;
        return clean switch
        {
            "bool" or "byte" or "sbyte" or "Boolean" or "Byte" or "SByte" => 1,
            "short" or "ushort" or "char" or "Int16" or "UInt16" or "Char" => 2,
            "int" or "uint" or "float" or "Int32" or "UInt32" or "Single" => 4,
            "long" or "ulong" or "double" or "Int64" or "UInt64" or "Double" or "IntPtr" or "UIntPtr" or "string" or "object" => 8,
            _ when KnownStructSize(clean) is { } ks => ks,
            _ => 8,
        };
    }

    private int ComputeStructSize(long typeId, string key, int depth)
    {
        if (depth > 6) return 8;
        if (_structSizeCache.TryGetValue(key, out var cached)) return cached;
        var maxEnd = 0;
        foreach (var rf in LoadRawFields(typeId))
        {
            if (rf.IsStatic || rf.IsConst) continue;
            var fsz = EstimateFieldSize(rf.TypeName, null);
            if (rf.Offset + fsz > maxEnd) maxEnd = rf.Offset + fsz;
        }

        var sz = maxEnd > 0 ? maxEnd : 4;
        _structSizeCache[key] = sz;
        return sz;
    }

    private List<RawFieldRow> LoadRawFields(long typeId)
    {
        if (_fieldsByTypeId.TryGetValue(typeId, out var cached))
            return cached;

        var rows = new List<RawFieldRow>();
        using var cmd = _con.CreateCommand();
        cmd.CommandText = "SELECT name, type_name, offset, is_static, is_const FROM fields WHERE type_id = $tid AND offset IS NOT NULL";
        cmd.Parameters.AddWithValue("$tid", typeId);
        using var r = cmd.ExecuteReader();
        while (r.Read())
        {
            var off = r.GetInt64(2);
            if (off < 0 || off > 0x100000) continue;
            rows.Add(new RawFieldRow(r.GetString(0), r.GetString(1), (int)off, r.GetInt32(3) != 0, r.GetInt32(4) != 0));
        }

        _fieldsByTypeId[typeId] = rows;
        return rows;
    }

    private (long Id, string Image, string Kind)? FindAssemblyCSharpType(string fullType)
    {
        var dot = fullType.LastIndexOf('.');
        var ns = dot >= 0 ? fullType[..dot] : "";
        var name = dot >= 0 ? fullType[(dot + 1)..] : fullType;

        using var cmd = _con.CreateCommand();
        cmd.CommandText = "SELECT id, image, kind FROM types WHERE image = $image AND namespace = $ns AND name = $name LIMIT 1";
        cmd.Parameters.AddWithValue("$image", _assemblyImage);
        cmd.Parameters.AddWithValue("$ns", ns);
        cmd.Parameters.AddWithValue("$name", name);
        using var r = cmd.ExecuteReader();
        if (r.Read())
            return (r.GetInt64(0), r.GetString(1), r.GetString(2));
        return LookupType(TypeNameHelper.StripGenericArgs(fullType), _assemblyImage);
    }

    private (long Id, string Image, string Kind)? LookupType(string fullType, string? preferImage)
    {
        var cacheKey = $"{preferImage ?? "*"}|{fullType}";
        if (_typeLookupCache.TryGetValue(cacheKey, out var cached))
            return cached;

        var candidates = new List<(long Id, string Image, string Kind)>();

        void Query(string ns, string name)
        {
            using var cmd = _con.CreateCommand();
            cmd.CommandText = "SELECT id, image, kind FROM types WHERE namespace = $ns AND (name = $name OR name LIKE $genPat)";
            cmd.Parameters.AddWithValue("$ns", ns);
            cmd.Parameters.AddWithValue("$name", name);
            cmd.Parameters.AddWithValue("$genPat", name + "<%");
            using var r = cmd.ExecuteReader();
            while (r.Read())
                candidates.Add((r.GetInt64(0), r.GetString(1), r.GetString(2)));
        }

        for (var idx = fullType.LastIndexOf('.'); idx >= 0; idx = fullType.LastIndexOf('.', idx - 1))
        {
            var ns = fullType[..idx];
            var suffix = fullType[(idx + 1)..];
            Query(ns, suffix);
            if (suffix.Contains('.'))
                Query("", suffix);
            if (idx == 0) break;
        }

        Query("", fullType);

        (long Id, string Image, string Kind)? found = null;
        if (candidates.Count > 0)
        {
            var preferred = preferImage is not null
                ? candidates.FirstOrDefault(c => string.Equals(c.Image, preferImage, StringComparison.OrdinalIgnoreCase))
                : default;
            found = preferred.Id != 0 ? preferred : candidates[0];
        }

        _typeLookupCache[cacheKey] = found;
        return found;
    }

    private static (string Name, bool IsStatic, int? ParamCount)? ParseDumpMethodDecl(string decl)
    {
        var open = decl.IndexOf('(');
        var close = decl.LastIndexOf(')');
        if (open <= 0 || close < open) return null;

        var isStatic = decl.Contains(" static ", StringComparison.Ordinal) ||
                       decl.StartsWith("static ", StringComparison.Ordinal);
        var prefix = decl[..open].Trim();
        var space = prefix.LastIndexOf(' ');
        var mName = space >= 0 ? prefix[(space + 1)..] : prefix;
        var gen = mName.IndexOf('<');
        if (gen > 0 && !mName.StartsWith('<')) mName = mName[..gen];
        if (mName == ".cctor") isStatic = true;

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

        return (mName, isStatic, paramCount);
    }

    private static void AddBinding(Dictionary<long, List<NativeMethodBinding>> map, long va, NativeMethodBinding binding)
    {
        if (!map.TryGetValue(va, out var list))
        {
            list = [];
            map[va] = list;
        }

        list.Add(binding);
    }

    private static int? PrimitiveSize(SpecialType? st) => st switch
    {
        SpecialType.System_Boolean or SpecialType.System_Byte or SpecialType.System_SByte => 1,
        SpecialType.System_Int16 or SpecialType.System_UInt16 or SpecialType.System_Char => 2,
        SpecialType.System_Int32 or SpecialType.System_UInt32 or SpecialType.System_Single => 4,
        SpecialType.System_Int64 or SpecialType.System_UInt64 or SpecialType.System_Double
            or SpecialType.System_IntPtr or SpecialType.System_UIntPtr => 8,
        _ => null,
    };

    private static int? KnownStructSize(string name)
    {
        var shortName = name.Contains('.') ? name[(name.LastIndexOf('.') + 1)..] : name;
        return shortName switch
        {
            "Vector2" or "Vector2Int" or "RangeInt" or "GradientAlphaKey" or "DateTime" or "TimeSpan" => 8,
            "Vector3" or "Vector3Int" => 12,
            "Vector4" or "Color" or "Quaternion" or "Rect" or "RectInt" or "Plane" or "Guid" or "Decimal" => 16,
            "Color32" or "LayerMask" => 4,
            "GradientColorKey" => 20,
            "Bounds" or "BoundsInt" or "Ray" or "Ray2D" => 24,
            "Keyframe" => 28,
            "RaycastHit" => 44,
            "Matrix4x4" => 64,
            _ => null,
        };
    }

    private static string ExtractTypeFromFieldDecl(string raw)
    {
        var parts = raw.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        for (var i = parts.Length - 1; i >= 0; i--)
        {
            if (parts[i] is "public" or "private" or "protected" or "internal" or "static" or "readonly" or "const" or "volatile")
                continue;
            return parts[i];
        }

        return raw;
    }

    [GeneratedRegex("^<([^>]+)>k__BackingField$")]
    private static partial Regex BackingFieldRegex();
}
