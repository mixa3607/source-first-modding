using System.Reflection;
using System.Text;
using LibCpp2IL;
using LibCpp2IL.BinaryStructures;
using LibCpp2IL.Metadata;

namespace Sfm.Il2Cpp.Services;

internal sealed class Il2CppTypeNamer
{
    private readonly Il2CppMetadata _meta;
    private readonly Il2CppBinary _bin;
    private readonly int _ptrSize;

    private readonly Dictionary<int, string> _typeDefCName = new();
    private readonly Dictionary<ulong, string> _genericClassCName = new();
    private readonly HashSet<string> _usedCNames = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _emittedArrayTypes = new(StringComparer.Ordinal);
    private readonly Dictionary<int, int> _valueTypeSizeCache = new();
    private readonly Dictionary<int, int> _valueTypeAlignCache = new();

    private static readonly HashSet<string> CKeywords = new(StringComparer.Ordinal)
    {
        "auto", "break", "case", "char", "const", "continue", "default", "do", "double",
        "else", "enum", "extern", "float", "for", "goto", "if", "inline", "int", "long",
        "register", "restrict", "return", "short", "signed", "sizeof", "static", "struct",
        "switch", "typedef", "union", "unsigned", "void", "volatile", "while", "_Bool",
        "_Complex", "_Imaginary", "bool", "true", "false", "class", "namespace", "new",
        "delete", "operator", "private", "protected", "public", "template", "this",
        "virtual", "friend", "klass", "monitor", "near", "far", "cdecl", "stdcall",
        "fastcall", "vectorcall", "asm", "extension", "_",
    };

    public Il2CppTypeNamer(Il2CppMetadata meta, Il2CppBinary bin)
    {
        _meta = meta;
        _bin = bin;
        _ptrSize = bin.PointerSizeBytes;
        AssignTypeNames();
    }

    public int TypeDefCount => _typeDefCName.Count;
    public int GenericClassCount => _genericClassCName.Count;
    public IReadOnlyDictionary<string, string> EmittedArrayTypes => _emittedArrayTypes;

    public string GetTypeDefCName(int typeIndex) => _typeDefCName[typeIndex];

    public string GetTypeDefCName(Il2CppTypeDefinition td)
    {
        var idx = td.TypeIndex.Value;
        return _typeDefCName.TryGetValue(idx, out var name)
            ? name
            : SanitizeIdent(td.FullName ?? $"Type_{idx}");
    }

    public bool TryGetGenericClassCName(ulong genericClassVa, out string name) =>
        _genericClassCName.TryGetValue(genericClassVa, out name!);

    public void RegisterArrayType(string arrayName, string elemCType) =>
        _emittedArrayTypes.TryAdd(arrayName, elemCType);

    private void AssignTypeNames()
    {
        for (var i = 0; i < _meta.typeDefs.Length; i++)
        {
            var td = _meta.typeDefs[i];
            var raw = td.FullName ?? $"Type_{i}";
            var cName = MakeUnique(SanitizeIdent(raw));
            _typeDefCName[i] = cName;
        }

        foreach (var t in _bin.AllTypes)
        {
            if (t.Type != Il2CppTypeEnum.IL2CPP_TYPE_GENERICINST)
                continue;
            var gcVa = t.Data.GenericClass;
            if (_genericClassCName.ContainsKey(gcVa))
                continue;
            try
            {
                var gc = t.GetGenericClass();
                var td = gc.TypeDefinition;
                var baseName = GetTypeDefCName(td);
                var args = gc.Context.ClassInst?.Types ?? [];
                var argPart = string.Join("_", args.Select(FormatTypeArgSlug));
                _genericClassCName[gcVa] = MakeUnique($"{baseName}_{argPart}");
            }
            catch
            {
                // Skip malformed generic instance
            }
        }
    }

    private string MakeUnique(string baseName)
    {
        if (_usedCNames.Add(baseName))
            return baseName;
        var n = 1;
        while (!_usedCNames.Add($"{baseName}_{n}"))
            n++;
        return $"{baseName}_{n}";
    }

    private static string FormatTypeArgSlug(Il2CppType t) => t.Type switch
    {
        Il2CppTypeEnum.IL2CPP_TYPE_BOOLEAN => "bool",
        Il2CppTypeEnum.IL2CPP_TYPE_CHAR => "char",
        Il2CppTypeEnum.IL2CPP_TYPE_I1 => "sbyte",
        Il2CppTypeEnum.IL2CPP_TYPE_U1 => "byte",
        Il2CppTypeEnum.IL2CPP_TYPE_I2 => "short",
        Il2CppTypeEnum.IL2CPP_TYPE_U2 => "ushort",
        Il2CppTypeEnum.IL2CPP_TYPE_I4 => "int",
        Il2CppTypeEnum.IL2CPP_TYPE_U4 => "uint",
        Il2CppTypeEnum.IL2CPP_TYPE_I8 => "long",
        Il2CppTypeEnum.IL2CPP_TYPE_U8 => "ulong",
        Il2CppTypeEnum.IL2CPP_TYPE_R4 => "float",
        Il2CppTypeEnum.IL2CPP_TYPE_R8 => "double",
        Il2CppTypeEnum.IL2CPP_TYPE_STRING => "string",
        Il2CppTypeEnum.IL2CPP_TYPE_OBJECT => "object",
        Il2CppTypeEnum.IL2CPP_TYPE_I => "nint",
        Il2CppTypeEnum.IL2CPP_TYPE_U => "nuint",
        Il2CppTypeEnum.IL2CPP_TYPE_CLASS or Il2CppTypeEnum.IL2CPP_TYPE_VALUETYPE =>
            SanitizeIdent(t.AsClass().Name ?? "T"),
        Il2CppTypeEnum.IL2CPP_TYPE_SZARRAY => $"{FormatTypeArgSlug(t.GetEncapsulatedType())}_arr",
        Il2CppTypeEnum.IL2CPP_TYPE_GENERICINST => SanitizeIdent(t.GetGenericClass().TypeDefinition.Name ?? "Gen"),
        _ => "T",
    };

    public static (Il2CppType Type, Il2CppType[]? NextArgs) ResolveGenericVar(
        Il2CppType t,
        Il2CppType[]? genericTypeArgs)
    {
        if (genericTypeArgs is not null && t.Type == Il2CppTypeEnum.IL2CPP_TYPE_VAR)
        {
            try
            {
                var idx = t.GetGenericParameterDef().genericParameterIndexInOwner;
                if (idx < genericTypeArgs.Length)
                    return (genericTypeArgs[idx], null);
            }
            catch
            {
                // Keep unresolved generic variable
            }
        }

        return (t, genericTypeArgs);
    }

    public string ToCType(
        Il2CppType t,
        bool isField = false,
        bool forParam = false,
        Il2CppType[]? genericTypeArgs = null,
        int depth = 0)
    {
        if (depth > 8)
            return "void*";
        (t, genericTypeArgs) = ResolveGenericVar(t, genericTypeArgs);
        string baseType;
        try
        {
            baseType = t.Type switch
            {
                Il2CppTypeEnum.IL2CPP_TYPE_VOID => "void",
                Il2CppTypeEnum.IL2CPP_TYPE_BOOLEAN => "bool",
                Il2CppTypeEnum.IL2CPP_TYPE_CHAR => "uint16_t",
                Il2CppTypeEnum.IL2CPP_TYPE_I1 => "int8_t",
                Il2CppTypeEnum.IL2CPP_TYPE_U1 => "uint8_t",
                Il2CppTypeEnum.IL2CPP_TYPE_I2 => "int16_t",
                Il2CppTypeEnum.IL2CPP_TYPE_U2 => "uint16_t",
                Il2CppTypeEnum.IL2CPP_TYPE_I4 => "int32_t",
                Il2CppTypeEnum.IL2CPP_TYPE_U4 => "uint32_t",
                Il2CppTypeEnum.IL2CPP_TYPE_I8 => "int64_t",
                Il2CppTypeEnum.IL2CPP_TYPE_U8 => "uint64_t",
                Il2CppTypeEnum.IL2CPP_TYPE_R4 => "float",
                Il2CppTypeEnum.IL2CPP_TYPE_R8 => "double",
                Il2CppTypeEnum.IL2CPP_TYPE_I => "intptr_t",
                Il2CppTypeEnum.IL2CPP_TYPE_U => "uintptr_t",
                Il2CppTypeEnum.IL2CPP_TYPE_STRING => "System_String_o*",
                Il2CppTypeEnum.IL2CPP_TYPE_OBJECT or Il2CppTypeEnum.IL2CPP_TYPE_TYPEDBYREF => "Il2CppObject*",
                Il2CppTypeEnum.IL2CPP_TYPE_PTR => ToPtrCType(t.GetEncapsulatedType(), genericTypeArgs, depth + 1),
                Il2CppTypeEnum.IL2CPP_TYPE_SZARRAY => ToArrayCType(t.GetEncapsulatedType(), genericTypeArgs, depth + 1),
                Il2CppTypeEnum.IL2CPP_TYPE_ARRAY => ToArrayCType(t.GetArrayElementType(), genericTypeArgs, depth + 1),
                Il2CppTypeEnum.IL2CPP_TYPE_CLASS => $"{GetTypeDefCName(t.AsClass())}_o*",
                Il2CppTypeEnum.IL2CPP_TYPE_VALUETYPE => ToValueTypeCType(t.AsClass()),
                Il2CppTypeEnum.IL2CPP_TYPE_GENERICINST => ToGenericInstCType(t),
                Il2CppTypeEnum.IL2CPP_TYPE_VAR or Il2CppTypeEnum.IL2CPP_TYPE_MVAR => "Il2CppObject*",
                _ => "void*",
            };
        }
        catch
        {
            baseType = "void*";
        }

        if (t.Byref == 1 && !isField)
            baseType += "*";

        return forParam && baseType == "void" ? "void*" : baseType;
    }

    private string ToPtrCType(Il2CppType elem, Il2CppType[]? genericTypeArgs, int depth)
    {
        (elem, genericTypeArgs) = ResolveGenericVar(elem, genericTypeArgs);
        if (elem.Type == Il2CppTypeEnum.IL2CPP_TYPE_VOID)
            return "void*";
        return ToCType(elem, isField: true, genericTypeArgs: genericTypeArgs, depth: depth + 1) + "*";
    }

    private string ToArrayCType(Il2CppType elem, Il2CppType[]? genericTypeArgs, int depth)
    {
        (elem, genericTypeArgs) = ResolveGenericVar(elem, genericTypeArgs);
        var slug = elem.Type switch
        {
            Il2CppTypeEnum.IL2CPP_TYPE_BOOLEAN => "System_Boolean",
            Il2CppTypeEnum.IL2CPP_TYPE_CHAR => "System_Char",
            Il2CppTypeEnum.IL2CPP_TYPE_I1 => "System_SByte",
            Il2CppTypeEnum.IL2CPP_TYPE_U1 => "System_Byte",
            Il2CppTypeEnum.IL2CPP_TYPE_I2 => "System_Int16",
            Il2CppTypeEnum.IL2CPP_TYPE_U2 => "System_UInt16",
            Il2CppTypeEnum.IL2CPP_TYPE_I4 => "System_Int32",
            Il2CppTypeEnum.IL2CPP_TYPE_U4 => "System_UInt32",
            Il2CppTypeEnum.IL2CPP_TYPE_I8 => "System_Int64",
            Il2CppTypeEnum.IL2CPP_TYPE_U8 => "System_UInt64",
            Il2CppTypeEnum.IL2CPP_TYPE_R4 => "System_Single",
            Il2CppTypeEnum.IL2CPP_TYPE_R8 => "System_Double",
            Il2CppTypeEnum.IL2CPP_TYPE_STRING => "System_String",
            Il2CppTypeEnum.IL2CPP_TYPE_OBJECT => "System_Object",
            Il2CppTypeEnum.IL2CPP_TYPE_CLASS or Il2CppTypeEnum.IL2CPP_TYPE_VALUETYPE => GetTypeDefCName(elem.AsClass()),
            Il2CppTypeEnum.IL2CPP_TYPE_GENERICINST when _genericClassCName.TryGetValue(elem.Data.GenericClass, out var gn) => gn,
            _ => "Il2CppObject",
        };
        var arrName = $"{slug}_array";
        var elemCType = ToCType(elem, isField: true, genericTypeArgs: genericTypeArgs, depth: depth + 1);
        if (elemCType == "void")
            elemCType = "void*";
        _emittedArrayTypes.TryAdd(arrName, elemCType);
        return $"{arrName}*";
    }

    public string ToValueTypeCType(Il2CppTypeDefinition td)
    {
        if (td.IsEnumType)
        {
            try
            {
                return ToCType(td.EnumUnderlyingType, isField: true);
            }
            catch
            {
                return "int32_t";
            }
        }

        return $"{GetTypeDefCName(td)}_o";
    }

    private string ToGenericInstCType(Il2CppType t)
    {
        var gc = t.GetGenericClass();
        var td = gc.TypeDefinition;
        var cName = _genericClassCName.TryGetValue(t.Data.GenericClass, out var gn) ? gn : GetTypeDefCName(td);
        if (td.IsValueType)
            return td.IsEnumType ? ToValueTypeCType(td) : $"{cName}_o";
        return $"{cName}_o*";
    }

    public string TypeToClassCType(Il2CppType t)
    {
        try
        {
            return t.Type switch
            {
                Il2CppTypeEnum.IL2CPP_TYPE_CLASS or Il2CppTypeEnum.IL2CPP_TYPE_VALUETYPE =>
                    $"{GetTypeDefCName(t.AsClass())}_c*",
                Il2CppTypeEnum.IL2CPP_TYPE_GENERICINST when _genericClassCName.TryGetValue(t.Data.GenericClass, out var gn) =>
                    $"{gn}_c*",
                _ => "Il2CppClass*",
            };
        }
        catch
        {
            return "Il2CppClass*";
        }
    }

    public string TypeToCBaseName(Il2CppType t)
    {
        try
        {
            return t.Type switch
            {
                Il2CppTypeEnum.IL2CPP_TYPE_CLASS or Il2CppTypeEnum.IL2CPP_TYPE_VALUETYPE => GetTypeDefCName(t.AsClass()),
                Il2CppTypeEnum.IL2CPP_TYPE_GENERICINST when _genericClassCName.TryGetValue(t.Data.GenericClass, out var gn) => gn,
                _ => SanitizeIdent(t.ToString()),
            };
        }
        catch
        {
            return "Il2CppObject";
        }
    }

    public int EstimateSizeOfType(Il2CppType t)
    {
        try
        {
            return t.Type switch
            {
                Il2CppTypeEnum.IL2CPP_TYPE_BOOLEAN or Il2CppTypeEnum.IL2CPP_TYPE_I1 or Il2CppTypeEnum.IL2CPP_TYPE_U1 => 1,
                Il2CppTypeEnum.IL2CPP_TYPE_CHAR or Il2CppTypeEnum.IL2CPP_TYPE_I2 or Il2CppTypeEnum.IL2CPP_TYPE_U2 => 2,
                Il2CppTypeEnum.IL2CPP_TYPE_I4 or Il2CppTypeEnum.IL2CPP_TYPE_U4 or Il2CppTypeEnum.IL2CPP_TYPE_R4 => 4,
                Il2CppTypeEnum.IL2CPP_TYPE_I8 or Il2CppTypeEnum.IL2CPP_TYPE_U8 or Il2CppTypeEnum.IL2CPP_TYPE_R8 => 8,
                Il2CppTypeEnum.IL2CPP_TYPE_VALUETYPE => EstimateValueTypeDefSize(t.AsClass()),
                Il2CppTypeEnum.IL2CPP_TYPE_GENERICINST when t.GetGenericClass().TypeDefinition is { IsValueType: true } vtd =>
                    EstimateValueTypeDefSize(vtd),
                _ => _ptrSize,
            };
        }
        catch
        {
            return _ptrSize;
        }
    }

    public int EstimateAlignOfType(Il2CppType t)
    {
        try
        {
            return t.Type switch
            {
                Il2CppTypeEnum.IL2CPP_TYPE_BOOLEAN or Il2CppTypeEnum.IL2CPP_TYPE_I1 or Il2CppTypeEnum.IL2CPP_TYPE_U1 => 1,
                Il2CppTypeEnum.IL2CPP_TYPE_CHAR or Il2CppTypeEnum.IL2CPP_TYPE_I2 or Il2CppTypeEnum.IL2CPP_TYPE_U2 => 2,
                Il2CppTypeEnum.IL2CPP_TYPE_I4 or Il2CppTypeEnum.IL2CPP_TYPE_U4 or Il2CppTypeEnum.IL2CPP_TYPE_R4 => 4,
                Il2CppTypeEnum.IL2CPP_TYPE_I8 or Il2CppTypeEnum.IL2CPP_TYPE_U8 or Il2CppTypeEnum.IL2CPP_TYPE_R8 => 8,
                Il2CppTypeEnum.IL2CPP_TYPE_VALUETYPE => EstimateValueTypeAlign(t.AsClass()),
                Il2CppTypeEnum.IL2CPP_TYPE_GENERICINST when t.GetGenericClass().TypeDefinition is { IsValueType: true } vtd =>
                    EstimateValueTypeAlign(vtd, t.GetGenericClass().Context.ClassInst?.Types),
                _ => _ptrSize,
            };
        }
        catch
        {
            return _ptrSize;
        }
    }

    private int EstimateValueTypeAlign(Il2CppTypeDefinition td, Il2CppType[]? genericTypeArgs = null)
    {
        if (td.IsEnumType)
        {
            try
            {
                return EstimateAlignOfType(td.EnumUnderlyingType);
            }
            catch
            {
                return 4;
            }
        }

        var idx = td.TypeIndex.Value;
        if (genericTypeArgs is null && _valueTypeAlignCache.TryGetValue(idx, out var cached))
            return cached;

        if (genericTypeArgs is null)
            _valueTypeAlignCache[idx] = 1;

        var maxAlign = 1;
        var fis = td.FieldInfos;
        if (fis is not null)
        {
            foreach (var fi in fis)
            {
                if ((fi.Attributes & (FieldAttributes.Static | FieldAttributes.Literal)) != 0)
                    continue;
                try
                {
                    var (ft, _) = ResolveGenericVar(_bin.GetType(fi.Field.typeIndex), genericTypeArgs);
                    var a = EstimateAlignOfType(ft);
                    if (a > maxAlign)
                        maxAlign = a;
                    if (maxAlign >= _ptrSize)
                        break;
                }
                catch
                {
                    // Skip malformed field
                }
            }
        }

        maxAlign = Math.Min(maxAlign, _ptrSize);
        if (genericTypeArgs is null)
            _valueTypeAlignCache[idx] = maxAlign;
        return maxAlign;
    }

    private int EstimateValueTypeDefSize(Il2CppTypeDefinition td)
    {
        var idx = td.TypeIndex.Value;
        if (_valueTypeSizeCache.TryGetValue(idx, out var cached))
            return cached;

        if (td.IsEnumType)
        {
            var esz = 4;
            try
            {
                esz = EstimateSizeOfType(td.EnumUnderlyingType);
            }
            catch
            {
                // Fallback to 4 bytes
            }

            _valueTypeSizeCache[idx] = esz;
            return esz;
        }

        _valueTypeSizeCache[idx] = _ptrSize;
        var sz = 0;
        try
        {
            var rawSizes = td.RawSizes;
            if (rawSizes.instance_size > 2 * _ptrSize)
                sz = (int)(rawSizes.instance_size - 2 * _ptrSize);
        }
        catch
        {
            // Fall through to field scan
        }

        if (sz <= 0 && td.FieldInfos is { } fis)
        {
            foreach (var fi in fis)
            {
                if ((fi.Attributes & FieldAttributes.Static) != 0 || fi.FieldOffset < 0)
                    continue;
                var fType = _bin.GetType(fi.Field.typeIndex);
                var end = fi.FieldOffset + EstimateSizeOfType(fType);
                if (end > sz)
                    sz = end;
            }
        }

        if (sz <= 0)
            sz = 1;
        _valueTypeSizeCache[idx] = sz;
        return sz;
    }

    public static string SanitizeIdent(string s)
    {
        if (string.IsNullOrEmpty(s))
            return "_empty";
        var sb = new StringBuilder(s.Length + 4);
        foreach (var c in s)
        {
            if (c is (>= 'a' and <= 'z') or (>= 'A' and <= 'Z') or (>= '0' and <= '9') or '_')
                sb.Append(c);
            else
                sb.Append('_');
        }

        if (sb.Length == 0 || char.IsDigit(sb[0]))
            sb.Insert(0, '_');
        var res = sb.ToString();
        return CKeywords.Contains(res) ? $"_{res}_v" : res;
    }

    public static string FormatCSharpType(Il2CppType t, int depth = 0)
    {
        if (depth > 8)
            return "object";
        try
        {
            var core = t.Type switch
            {
                Il2CppTypeEnum.IL2CPP_TYPE_VOID => "void",
                Il2CppTypeEnum.IL2CPP_TYPE_BOOLEAN => "bool",
                Il2CppTypeEnum.IL2CPP_TYPE_CHAR => "char",
                Il2CppTypeEnum.IL2CPP_TYPE_I1 => "sbyte",
                Il2CppTypeEnum.IL2CPP_TYPE_U1 => "byte",
                Il2CppTypeEnum.IL2CPP_TYPE_I2 => "short",
                Il2CppTypeEnum.IL2CPP_TYPE_U2 => "ushort",
                Il2CppTypeEnum.IL2CPP_TYPE_I4 => "int",
                Il2CppTypeEnum.IL2CPP_TYPE_U4 => "uint",
                Il2CppTypeEnum.IL2CPP_TYPE_I8 => "long",
                Il2CppTypeEnum.IL2CPP_TYPE_U8 => "ulong",
                Il2CppTypeEnum.IL2CPP_TYPE_R4 => "float",
                Il2CppTypeEnum.IL2CPP_TYPE_R8 => "double",
                Il2CppTypeEnum.IL2CPP_TYPE_STRING => "string",
                Il2CppTypeEnum.IL2CPP_TYPE_OBJECT => "object",
                Il2CppTypeEnum.IL2CPP_TYPE_I => "IntPtr",
                Il2CppTypeEnum.IL2CPP_TYPE_U => "UIntPtr",
                Il2CppTypeEnum.IL2CPP_TYPE_TYPEDBYREF => "TypedReference",
                Il2CppTypeEnum.IL2CPP_TYPE_SZARRAY => $"{FormatCSharpType(t.GetEncapsulatedType(), depth + 1)}[]",
                Il2CppTypeEnum.IL2CPP_TYPE_ARRAY => $"{FormatCSharpType(t.GetArrayElementType(), depth + 1)}[{new string(',', Math.Max(0, t.GetArrayRank() - 1))}]",
                Il2CppTypeEnum.IL2CPP_TYPE_PTR => $"{FormatCSharpType(t.GetEncapsulatedType(), depth + 1)}*",
                Il2CppTypeEnum.IL2CPP_TYPE_CLASS or Il2CppTypeEnum.IL2CPP_TYPE_VALUETYPE =>
                    FormatQualifiedCSharpName(t.AsClass()),
                Il2CppTypeEnum.IL2CPP_TYPE_GENERICINST => FormatGenericInstCSharp(t, depth + 1),
                Il2CppTypeEnum.IL2CPP_TYPE_VAR => $"!{t.GetGenericParameterDef().genericParameterIndexInOwner}",
                Il2CppTypeEnum.IL2CPP_TYPE_MVAR => $"!!{t.GetGenericParameterDef().genericParameterIndexInOwner}",
                _ => "object",
            };
            return t.Byref == 1 ? $"ref {core}" : core;
        }
        catch
        {
            return "object";
        }
    }

    private static string FormatGenericInstCSharp(Il2CppType t, int depth)
    {
        var gc = t.GetGenericClass();
        var td = gc.TypeDefinition;
        var baseName = FormatQualifiedCSharpName(td);
        var args = gc.Context.ClassInst?.Types;
        if (args is null || args.Length == 0)
            return baseName;
        return $"{baseName}<{string.Join(", ", args.Select(a => FormatCSharpType(a, depth)))}>";
    }

    public static string FormatQualifiedCSharpName(Il2CppTypeDefinition td)
    {
        var chain = new List<string>();
        var cur = td;
        var guard = 0;
        string? ns = null;
        while (guard++ < 16)
        {
            chain.Add(StripGenericArity(cur.Name ?? "object"));
            if (cur.DeclaringType is { } parent)
            {
                cur = parent;
                continue;
            }

            ns = cur.Namespace;
            break;
        }

        chain.Reverse();
        var joined = string.Join(".", chain);
        return string.IsNullOrEmpty(ns) ? joined : $"{ns}.{joined}";
    }

    public static string StripGenericArity(string name)
    {
        var tick = name.IndexOf('`');
        return tick > 0 ? name[..tick] : name;
    }

    public static string FormatTypeDisplayName(Il2CppTypeDefinition td)
    {
        var raw = td.Name ?? string.Empty;
        var tick = raw.IndexOf('`');
        if (tick <= 0)
            return raw;

        var baseName = raw[..tick];
        if (!int.TryParse(raw[(tick + 1)..], System.Globalization.CultureInfo.InvariantCulture, out var arity) ||
            arity <= 0)
        {
            return baseName;
        }

        var gc = td.GenericContainer;
        if (gc is null || gc.genericParameterCount < arity)
            return baseName;

        var ownParams = gc.GenericParameters.TakeLast(arity).Select(p => p.Name ?? "T");
        return $"{baseName}<{string.Join(", ", ownParams)}>";
    }
}
