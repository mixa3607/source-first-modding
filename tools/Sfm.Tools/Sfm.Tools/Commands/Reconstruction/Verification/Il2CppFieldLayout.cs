using Microsoft.CodeAnalysis;
using Sfm.Tools.Services.Roslyn;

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

internal sealed class Il2CppFieldLayout
{
    private readonly Il2CppIndex _index;
    private readonly string _assembly;
    private readonly string _assemblyImage;
    private readonly Dictionary<string, int> _structSizeCache = new(StringComparer.Ordinal);

    private sealed record RawFieldRow(string Name, string TypeName, int Offset, bool IsStatic, bool IsConst);

    public Il2CppFieldLayout(Il2CppIndex index, string assembly = "Assembly-CSharp")
    {
        _index = index;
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
            foreach (var nested in _index.GetNestedTypes(targetType.Value.Id))
                typeIds.Add((nested.Id, nested.QualifiedName));

            foreach (var (tid, declFull) in typeIds)
            {
                foreach (var dm in _index.GetDumpMethods(tid))
                {
                    if (dm.Va is not { } va) continue;
                    if (Il2CppIndex.ParseDumpMethodDeclaration(dm.Declaration) is { } parsed)
                    {
                        AddBinding(result, va, new NativeMethodBinding(declFull, parsed.Name, parsed.IsStatic, parsed.ParamCount));
                    }
                }
            }
        }

        // Fallback for open generic types or non-generic types with only generic methods in script_methods
        if (result.Count == 0)
        {
            foreach (var (va, sname) in _index.GetOpenGenericScriptMethods(fullType))
            {
                if (!TypeNameHelper.TryParseNativeMethodName(sname, out var declFull, out var mName))
                    continue;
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
                !string.Equals(asm, CandidateCompiler.CandidateAssemblyName, StringComparison.OrdinalIgnoreCase))
            {
                break;
            }

            var btFull = NormalizeTypeFull(bt, shadowedFullName, strippedTarget);
            var typeRec = _index.FindType(btFull, _assemblyImage);
            if (typeRec is null) continue;

            foreach (var va in _index.GetDistinctMethodVas(typeRec.Value.Id))
                vas.Add(va);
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
                ? (string.Equals(an, CandidateCompiler.CandidateAssemblyName, StringComparison.Ordinal) ? _assemblyImage : an + ".dll")
                : null;
            var typeRec = _index.FindType(declFull, preferImage);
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
            ? (string.Equals(an, CandidateCompiler.CandidateAssemblyName, StringComparison.Ordinal) ? _assemblyImage : an + ".dll")
            : null;
        var typeRec = _index.FindType(declFull, preferImage);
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

    public static string FormatSymbolFull(INamedTypeSymbol type) =>
        RoslynReferenceLoader.FormatDotFullName(type);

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
        if (returnType is INamedTypeSymbol nts)
        {
            if (KnownStructSizeByFullName(FormatSymbolFull(nts)) is { } ksz)
                return ksz is not (1 or 2 or 4 or 8);

            var instFields = nts.GetMembers().OfType<IFieldSymbol>().Where(f => !f.IsStatic && !f.IsConst).ToList();
            if (instFields.Count == 0)
                return false;

            var offset = 0;
            var maxAlign = 1;
            foreach (var f in instFields)
            {
                var (fieldSize, fieldAlign) = EstimateFieldLayout(f.Type);
                maxAlign = Math.Max(maxAlign, fieldAlign);
                offset = AlignUp(offset, fieldAlign) + fieldSize;
            }

            var totalBytes = AlignUp(offset, maxAlign);
            return totalBytes > 8 || totalBytes is 3 or 5 or 6 or 7;
        }

        return false;
    }

    private static (int Size, int Align) EstimateFieldLayout(ITypeSymbol type)
    {
        if (type.IsReferenceType)
            return (8, 8);
        if (type.TypeKind == TypeKind.Enum)
        {
            var underlying = (type as INamedTypeSymbol)?.EnumUnderlyingType;
            var sz = PrimitiveSize(underlying?.SpecialType) ?? 4;
            return (sz, sz);
        }

        if (PrimitiveSize(type.SpecialType) is { } ps)
            return (ps, ps);

        if (type is INamedTypeSymbol nts && KnownStructSizeByFullName(FormatSymbolFull(nts)) is { } ksz)
            return (ksz, Math.Min(ksz, 8));

        return (8, 8);
    }

    private static int AlignUp(int value, int alignment) =>
        alignment <= 1 ? value : (value + alignment - 1) & ~(alignment - 1);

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

            var isBacking = TypeNameHelper.TryExtractBackingPropertyName(rf.Name, out var backingPropName);
            var logicalName = isBacking ? backingPropName : rf.Name;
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
            if (roslynType is INamedTypeSymbol nts)
            {
                var full = FormatSymbolFull(nts);
                if (KnownStructSizeByFullName(full) is { } ks) return ks;
                if (nts.TypeKind == TypeKind.Struct && _index.FindType(full, null) is { } rec)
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
            _ when KnownStructSizeFromDecl(clean) is { } ks => ks,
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
        var rows = new List<RawFieldRow>();
        foreach (var f in _index.GetFields(typeId))
        {
            if (f.Offset is { } off)
                rows.Add(new RawFieldRow(f.Name, f.TypeName, off, f.IsStatic, f.IsConst));
        }

        return rows;
    }

    private Il2CppTypeRow? FindAssemblyCSharpType(string fullType) =>
        _index.FindExactAssemblyType(fullType, _assembly)
        ?? _index.FindType(fullType, _assemblyImage);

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

    private static int? KnownStructSizeByFullName(string fullName) => fullName switch
    {
        "UnityEngine.Vector2" or "UnityEngine.Vector2Int" or "UnityEngine.RangeInt" or "UnityEngine.GradientAlphaKey"
            or "System.DateTime" or "System.TimeSpan" => 8,
        "UnityEngine.Vector3" or "UnityEngine.Vector3Int" => 12,
        "UnityEngine.Vector4" or "UnityEngine.Color" or "UnityEngine.Quaternion" or "UnityEngine.Rect"
            or "UnityEngine.RectInt" or "UnityEngine.Plane" or "System.Guid" or "System.Decimal" => 16,
        "UnityEngine.Color32" or "UnityEngine.LayerMask" => 4,
        "UnityEngine.GradientColorKey" => 20,
        "UnityEngine.Bounds" or "UnityEngine.BoundsInt" or "UnityEngine.Ray" or "UnityEngine.Ray2D" => 24,
        "UnityEngine.Keyframe" => 28,
        "UnityEngine.RaycastHit" => 44,
        "UnityEngine.Matrix4x4" => 64,
        _ => null,
    };

    private static int? KnownStructSizeFromDecl(string declType)
    {
        if (declType.Contains('.'))
            return KnownStructSizeByFullName(declType);

        // dump.cs field declarations omit namespaces; probe known UnityEngine/System struct names only as a fallback.
        return KnownStructSizeByFullName("UnityEngine." + declType)
               ?? KnownStructSizeByFullName("System." + declType);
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
}
