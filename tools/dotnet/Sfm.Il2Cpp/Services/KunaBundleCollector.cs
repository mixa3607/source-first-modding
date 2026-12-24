using System.Buffers.Binary;
using System.Globalization;
using System.Reflection;
using System.Reflection.PortableExecutable;
using System.Text;
using LibCpp2IL;
using LibCpp2IL.BinaryStructures;
using LibCpp2IL.Metadata;
using Microsoft.Extensions.Logging;

namespace Sfm.Il2Cpp.Services;

internal sealed class KunaBundleCollector(
    LibCpp2IlContext ctx,
    Il2CppTypeNamer namer,
    ulong imageBase,
    PEReader peReader,
    ILogger logger)
{
    private readonly LibCpp2IlContext _ctx = ctx;
    private readonly Il2CppMetadata _meta = ctx.Metadata;
    private readonly Il2CppBinary _bin = ctx.Binary;
    private readonly Il2CppTypeNamer _namer = namer;
    private readonly ulong _imageBase = imageBase;
    private readonly PEReader _peReader = peReader;
    private readonly ILogger _logger = logger;
    private readonly int _ptrSize = ctx.Binary.PointerSizeBytes;
    private readonly Dictionary<int, ulong> _methodSpecPointers = BuildMethodSpecPointers(ctx);

    private static Dictionary<int, ulong> BuildMethodSpecPointers(LibCpp2IlContext ctx)
    {
        var map = new Dictionary<int, ulong>();
        var cursors = new Dictionary<Il2CppMethodDefinition, int>();
        foreach (var table in ctx.Metadata.genericMethodTables)
        {
            var specIdx = table.GenericMethodIndex;
            if (specIdx < 0)
                continue;
            try
            {
                var ms = ctx.Metadata.GetMethodSpec(specIdx);
                var mdef = ms.MethodDefinition;
                if (mdef is null || !ctx.Binary.ConcreteGenericMethods.TryGetValue(mdef, out var list))
                    continue;
                cursors.TryGetValue(mdef, out var idx);
                cursors[mdef] = idx + 1;
                if (idx < list.Count && list[idx].GenericVariantPtr > 0)
                    map[specIdx] = list[idx].GenericVariantPtr;
            }
            catch
            {
                // Skip malformed generic method table entry
            }
        }

        return map;
    }

    public ClassLayoutInfo ComputeClassLayout()
    {
        var v = _meta.MetadataVersion;
        if (v >= 108f)
        {
            return new ClassLayoutInfo
            {
                StaticFieldsOffset = 0x98,
                RgctxDataOffset = 0xA0,
                CctorFinishedOffset = 0xD8,
                VtableOffset = 0x130,
                MethodRgctxOffset = 0x38,
                HeaderVariant = "v108+",
            };
        }

        if (v >= 29f)
        {
            return new ClassLayoutInfo
            {
                StaticFieldsOffset = 0xB8,
                RgctxDataOffset = 0xC0,
                CctorFinishedOffset = 0xE0,
                VtableOffset = 0x138,
                MethodRgctxOffset = 0x38,
                HeaderVariant = "v29",
            };
        }

        if (v >= 27f)
        {
            return new ClassLayoutInfo
            {
                StaticFieldsOffset = 0xB8,
                RgctxDataOffset = 0xC0,
                CctorFinishedOffset = 0xE0,
                VtableOffset = 0x138,
                MethodRgctxOffset = 0x30,
                HeaderVariant = "v27",
            };
        }

        return new ClassLayoutInfo
        {
            StaticFieldsOffset = 0xB8,
            RgctxDataOffset = 0xC0,
            CctorFinishedOffset = 0xD4,
            VtableOffset = 0x128,
            MethodRgctxOffset = 0x30,
            HeaderVariant = "v24",
        };
    }

    public (
        Dictionary<string, Dictionary<string, string>> Enums,
        Dictionary<string, string> FieldEnumTypes,
        Dictionary<string, string> QualifiedFieldEnums
    ) CollectEnums()
    {
        var enums = new Dictionary<string, Dictionary<string, string>>(StringComparer.Ordinal);
        var enumFullNames = new Dictionary<int, string>();
        var fieldEnumTypes = new Dictionary<string, string>(StringComparer.Ordinal);
        var qualifiedFieldEnums = new Dictionary<string, string>(StringComparer.Ordinal);
        var ambiguousShortFields = new HashSet<string>(StringComparer.Ordinal);

        for (var i = 0; i < _meta.typeDefs.Length; i++)
        {
            var td = _meta.typeDefs[i];
            if (!td.IsEnumType)
                continue;

            var fullKey = !string.IsNullOrEmpty(td.FullName) ? td.FullName : (td.Name ?? $"Enum_{i}");
            enumFullNames[i] = fullKey;

            var members = new Dictionary<string, string>(StringComparer.Ordinal);
            if (td.FieldInfos is { } fis)
            {
                foreach (var fi in fis)
                {
                    if ((fi.Attributes & FieldAttributes.Literal) == 0 || fi.DefaultValue is null)
                        continue;
                    var valStr = FormatEnumInteger(fi.DefaultValue);
                    if (valStr is not null && !string.IsNullOrEmpty(fi.Field.Name))
                        members.TryAdd(valStr, fi.Field.Name);
                }
            }

            if (members.Count > 0)
                enums[fullKey] = members;
        }

        for (var i = 0; i < _meta.typeDefs.Length; i++)
        {
            var td = _meta.typeDefs[i];
            if (td.IsEnumType || td.FieldInfos is not { } fis)
                continue;

            var ownerCName = _namer.GetTypeDefCName(td);
            foreach (var fi in fis)
            {
                if ((fi.Attributes & FieldAttributes.Literal) != 0)
                    continue;
                try
                {
                    var fType = _bin.GetType(fi.Field.typeIndex);
                    if (fType.Type != Il2CppTypeEnum.IL2CPP_TYPE_VALUETYPE)
                        continue;
                    var fTd = fType.AsClass();
                    if (!fTd.IsEnumType || !enumFullNames.TryGetValue(fTd.TypeIndex.Value, out var enumName))
                        continue;
                    var fName = Il2CppTypeNamer.SanitizeIdent(fi.Field.Name ?? string.Empty);
                    if (string.IsNullOrEmpty(fName))
                        continue;

                    qualifiedFieldEnums[$"{ownerCName}.{fName}"] = enumName;
                    if (ambiguousShortFields.Contains(fName))
                        continue;

                    if (fieldEnumTypes.TryGetValue(fName, out var existing) && existing != enumName)
                    {
                        fieldEnumTypes.Remove(fName);
                        ambiguousShortFields.Add(fName);
                    }
                    else
                    {
                        fieldEnumTypes[fName] = enumName;
                    }
                }
                catch
                {
                    // Ignore malformed field type
                }
            }
        }

        return (enums, fieldEnumTypes, qualifiedFieldEnums);
    }

    public static long? TryConvertEnumInteger(object val) => val switch
    {
        sbyte v => v,
        byte v => v,
        short v => v,
        ushort v => v,
        int v => v,
        uint v => v,
        long v => v,
        ulong v => unchecked((long)v),
        _ => null,
    };

    public static string? FormatEnumInteger(object val) =>
        TryConvertEnumInteger(val)?.ToString(CultureInfo.InvariantCulture);

    public static bool IsOpenGeneric(Il2CppMethodDefinition md, Il2CppTypeDefinition? td) =>
        !md.genericContainerIndex.IsNull || (td is not null && !td.GenericContainerIndex.IsNull);

    public Dictionary<string, List<RgctxEntry>> CollectRgctx()
    {
        var result = new Dictionary<string, List<RgctxEntry>>(StringComparer.Ordinal);

        for (var i = 0; i < _meta.typeDefs.Length; i++)
        {
            var td = _meta.typeDefs[i];
            Il2CppRGCTXDefinition[] rgctxs;
            try
            {
                rgctxs = td.RgctXs;
            }
            catch
            {
                continue;
            }

            if (rgctxs.Length == 0)
                continue;

            var entries = DecodeRgctxEntries(rgctxs);
            if (entries.Count > 0)
                result[$"T:{_namer.GetTypeDefCName(td)}"] = entries;
        }

        for (var i = 0; i < _meta.methodDefs.Length; i++)
        {
            var md = _meta.methodDefs[i];
            Il2CppRGCTXDefinition[] rgctxs;
            try
            {
                rgctxs = md.RgctXs;
            }
            catch
            {
                continue;
            }

            if (rgctxs.Length == 0)
                continue;

            var entries = DecodeRgctxEntries(rgctxs);
            if (entries.Count > 0)
                result[$"M:{md.MethodIndex.Value}"] = entries;
        }

        return result;
    }

    private List<RgctxEntry> DecodeRgctxEntries(Il2CppRGCTXDefinition[] rgctxs)
    {
        var list = new List<RgctxEntry>(rgctxs.Length);
        for (var idx = 0; idx < rgctxs.Length; idx++)
        {
            var r = rgctxs[idx];
            var kind = r.type switch
            {
                Il2CppRGCTXDataType.IL2CPP_RGCTX_DATA_TYPE => "type",
                Il2CppRGCTXDataType.IL2CPP_RGCTX_DATA_CLASS => "class",
                Il2CppRGCTXDataType.IL2CPP_RGCTX_DATA_METHOD => "method",
                Il2CppRGCTXDataType.IL2CPP_RGCTX_DATA_ARRAY => "array",
                Il2CppRGCTXDataType.IL2CPP_RGCTX_DATA_CONSTRAINED => "constrained",
                Il2CppRGCTXDataType.IL2CPP_RGCTX_DATA_CONSTRAINED_CALL_METHOD => "constrained_method",
                Il2CppRGCTXDataType.IL2CPP_RGCTX_DATA_FIELD_OFFSET_TYPE => "field_offset_type",
                Il2CppRGCTXDataType.IL2CPP_RGCTX_DATA_FIELD_OFFSET_FIELD => "field_offset_field",
                _ => $"unknown_{(int)r.type}",
            };

            string name;
            string? cType = null;
            ulong? methodRva = null;

            try
            {
                switch (r.type)
                {
                    case Il2CppRGCTXDataType.IL2CPP_RGCTX_DATA_TYPE:
                    case Il2CppRGCTXDataType.IL2CPP_RGCTX_DATA_CLASS:
                    case Il2CppRGCTXDataType.IL2CPP_RGCTX_DATA_ARRAY:
                    case Il2CppRGCTXDataType.IL2CPP_RGCTX_DATA_CONSTRAINED:
                    case Il2CppRGCTXDataType.IL2CPP_RGCTX_DATA_FIELD_OFFSET_TYPE:
                        var t = r.Type;
                        name = t.ToString();
                        cType = _namer.ToCType(t, isField: true);
                        break;
                    case Il2CppRGCTXDataType.IL2CPP_RGCTX_DATA_METHOD:
                    case Il2CppRGCTXDataType.IL2CPP_RGCTX_DATA_CONSTRAINED_CALL_METHOD:
                        var ms = r.MethodSpec;
                        name = ms.ToString();
                        if (_methodSpecPointers.TryGetValue(r.MethodIndex, out var rgctxPtr) &&
                            rgctxPtr > _imageBase)
                        {
                            methodRva = _bin.GetRva(rgctxPtr);
                        }

                        break;
                    default:
                        name = $"idx_{r.TypeIndex}";
                        break;
                }
            }
            catch
            {
                name = $"idx_{r.TypeIndex}";
            }

            list.Add(new RgctxEntry
            {
                Index = idx,
                Kind = kind,
                Name = name,
                CType = cType,
                MethodRva = methodRva,
            });
        }

        return list;
    }

    public (List<KunaMethodEntry> Methods, List<ulong> Addresses) CollectMethods(
        Dictionary<string, List<RgctxEntry>> rgctx)
    {
        var methods = new List<KunaMethodEntry>(_meta.methodDefs.Length);
        var addrSet = new SortedSet<ulong>();

        for (var i = 0; i < _meta.methodDefs.Length; i++)
        {
            var md = _meta.methodDefs[i];
            var td = md.DeclaringType;
            if (IsOpenGeneric(md, td))
                continue;

            ulong ptr;
            try
            {
                ptr = md.MethodPointer;
            }
            catch
            {
                continue;
            }

            if (ptr <= _imageBase)
                continue;

            var rva = _bin.GetRva(ptr);
            addrSet.Add(rva);

            var typeFullName = td is not null ? Il2CppTypeNamer.FormatQualifiedCSharpName(td) : "Global";
            var methodFullName = $"{typeFullName}$${md.Name}";
            var cFuncName = Il2CppTypeNamer.SanitizeIdent(methodFullName);
            var isStatic = (md.Attributes & MethodAttributes.Static) != 0;

            var sig = BuildMethodSignature(md, td, cFuncName, isStatic);
            var rgctxMethodKey = rgctx.ContainsKey($"M:{md.MethodIndex.Value}") ? $"M:{md.MethodIndex.Value}" : null;
            var rgctxTypeKey = td is not null && rgctx.ContainsKey($"T:{_namer.GetTypeDefCName(td)}")
                ? $"T:{_namer.GetTypeDefCName(td)}"
                : null;

            methods.Add(new KunaMethodEntry
            {
                Rva = rva,
                Name = methodFullName,
                CName = cFuncName,
                Signature = sig,
                DeclaringType = td is not null ? _namer.GetTypeDefCName(td) : null,
                IsStatic = isStatic,
                IsGenericInstance = false,
                RgctxMethodKey = rgctxMethodKey,
                RgctxTypeKey = rgctxTypeKey,
            });
        }

        foreach (var (ptr, mrefs) in _bin.ConcreteGenericImplementationsByAddress)
        {
            if (ptr <= _imageBase)
                continue;
            var rva = _bin.GetRva(ptr);
            addrSet.Add(rva);

            foreach (var mr in mrefs)
            {
                if (mr.AdjustorThunkPtr > _imageBase)
                    addrSet.Add(_bin.GetRva(mr.AdjustorThunkPtr));

                var md = mr.BaseMethod;
                var td = mr.DeclaringType;
                var name = FormatGenericMethodName(mr);
                var cFuncName = Il2CppTypeNamer.SanitizeIdent(name);
                var isStatic = (md.Attributes & MethodAttributes.Static) != 0;
                var sig = BuildMethodSignature(md, td, cFuncName, isStatic);

                var rgctxMethodKey = rgctx.ContainsKey($"M:{md.MethodIndex.Value}") ? $"M:{md.MethodIndex.Value}" : null;
                var rgctxTypeKey = rgctx.ContainsKey($"T:{_namer.GetTypeDefCName(td)}")
                    ? $"T:{_namer.GetTypeDefCName(td)}"
                    : null;

                methods.Add(new KunaMethodEntry
                {
                    Rva = rva,
                    Name = name,
                    CName = cFuncName,
                    Signature = sig,
                    DeclaringType = _namer.GetTypeDefCName(td),
                    IsStatic = isStatic,
                    IsGenericInstance = true,
                    RgctxMethodKey = rgctxMethodKey,
                    RgctxTypeKey = rgctxTypeKey,
                });
            }
        }

        return (methods, addrSet.ToList());
    }

    public List<ulong> CollectPePdataStarts()
    {
        var starts = new List<ulong>();
        try
        {
            var excDir = _peReader.PEHeaders.PEHeader?.ExceptionTableDirectory ?? default;
            if (excDir.Size <= 0 || excDir.RelativeVirtualAddress <= 0)
                return starts;

            var sectionData = _peReader.GetSectionData(excDir.RelativeVirtualAddress);
            var maxLen = Math.Min(excDir.Size, sectionData.Length);
            var reader = sectionData.GetReader(0, maxLen);
            while (reader.RemainingBytes >= 12)
            {
                var begin = reader.ReadUInt32();
                var end = reader.ReadUInt32();
                _ = reader.ReadUInt32(); // unwind info RVA
                if (begin == 0 || end <= begin)
                    continue;
                starts.Add(begin);
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not parse PE exception directory (.pdata)");
        }

        return starts;
    }

    private static string FormatGenericMethodName(Cpp2IlMethodRef mr)
    {
        var sb = new StringBuilder();
        sb.Append(Il2CppTypeNamer.FormatQualifiedCSharpName(mr.DeclaringType));
        if (mr.TypeGenericParams.Length > 0)
            sb.Append('<').Append(string.Join(", ", mr.TypeGenericParams.Select(t => Il2CppTypeNamer.FormatCSharpType(t)))).Append('>');
        sb.Append("$$").Append(mr.BaseMethod.Name);
        if (mr.MethodGenericParams.Length > 0)
            sb.Append('<').Append(string.Join(", ", mr.MethodGenericParams.Select(t => Il2CppTypeNamer.FormatCSharpType(t)))).Append('>');
        return sb.ToString();
    }

    private string BuildMethodSignature(Il2CppMethodDefinition md, Il2CppTypeDefinition? td, string cFuncName, bool isStatic)
    {
        var retType = "void";
        try
        {
            if (md.RawReturnType is not null)
                retType = _namer.ToCType(md.RawReturnType);
        }
        catch
        {
            // Keep void fallback
        }

        var parts = new List<string>();
        var usedParamNames = new HashSet<string>(StringComparer.Ordinal);

        if (!isStatic && td is not null)
        {
            var thisType = $"{_namer.GetTypeDefCName(td)}_o*";
            parts.Add($"{thisType} __this");
            usedParamNames.Add("__this");
        }
        else if (_meta.MetadataVersion <= 24.5f)
        {
            parts.Add("Il2CppObject* __this");
            usedParamNames.Add("__this");
        }

        if (md.InternalParameterData is { } paramDefs)
        {
            for (var p = 0; p < paramDefs.Length; p++)
            {
                var pd = paramDefs[p];
                var pType = "void*";
                try
                {
                    pType = _namer.ToCType(_bin.GetType(pd.typeIndex), forParam: true);
                }
                catch
                {
                    // Keep void* fallback
                }

                var rawPName = pd.nameIndex >= 0 ? _meta.GetStringFromIndex(pd.nameIndex) : $"arg{p}";
                var pName = Il2CppTypeNamer.SanitizeIdent(string.IsNullOrWhiteSpace(rawPName) ? $"arg{p}" : rawPName);
                while (!usedParamNames.Add(pName))
                    pName += $"_{p}";
                parts.Add($"{pType} {pName}");
            }
        }

        var methodParam = usedParamNames.Contains("method") ? "method_info" : "method";
        parts.Add($"const MethodInfo* {methodParam}");
        return $"{retType} {cFuncName}({string.Join(", ", parts)});";
    }

    public (
        List<KunaStringEntry> Strings,
        List<KunaMetadataEntry> Metadata,
        List<KunaMetadataMethodEntry> MetadataMethods
    ) CollectMetadataUsages()
    {
        var strings = new List<KunaStringEntry>();
        var metadata = new List<KunaMetadataEntry>();
        var metadataMethods = new List<KunaMetadataMethodEntry>();
        var seenRvas = new HashSet<ulong>();

        if (_meta.MetadataVersion < 27f)
        {
            if (_meta.metadataUsageDic is not null)
            {
                foreach (var (usageTypeRaw, dict) in _meta.metadataUsageDic)
                {
                    var ut = (MetadataUsageType)usageTypeRaw;
                    foreach (var (destIdx, val) in dict)
                    {
                        var va = _bin.GetRawMetadataUsage(destIdx);
                        if (va <= _imageBase)
                            continue;
                        var mu = new MetadataUsage(ut, va, val, _ctx);
                        if (mu.IsValid)
                            RecordMetadataUsage(mu, _bin.GetRva(va), seenRvas, strings, metadata, metadataMethods);
                    }
                }
            }
        }
        else
        {
            foreach (var sec in _peReader.PEHeaders.SectionHeaders)
            {
                var isData = (sec.SectionCharacteristics & SectionCharacteristics.ContainsInitializedData) != 0;
                var isWrite = (sec.SectionCharacteristics & SectionCharacteristics.MemWrite) != 0;
                if (!isData || !isWrite || sec.SizeOfRawData < _ptrSize)
                    continue;

                var sectionData = _peReader.GetSectionData(sec.VirtualAddress);
                var content = sectionData.GetContent();
                var len = Math.Min(sec.SizeOfRawData, content.Length);
                var span = content.AsSpan(0, len);

                for (var off = 0; off + _ptrSize <= len; off += _ptrSize)
                {
                    var val = _ptrSize == 8
                        ? BinaryPrimitives.ReadUInt64LittleEndian(span.Slice(off, 8))
                        : BinaryPrimitives.ReadUInt32LittleEndian(span.Slice(off, 4));

                    if (val == 0 || val > uint.MaxValue || (val & 1) == 0)
                        continue;

                    var encoded = (uint)val;
                    var encodedType = (encoded & 0xE000_0000u) >> 29;
                    if (encodedType is 0 or > 6)
                        continue;

                    var rva = (ulong)sec.VirtualAddress + (ulong)off;
                    var va = _imageBase + rva;

                    var mu = DecodeUsageStrict(encoded, va);
                    if (mu is { IsValid: true })
                        RecordMetadataUsage(mu, rva, seenRvas, strings, metadata, metadataMethods);
                }
            }
        }

        return (strings, metadata, metadataMethods);
    }

    private MetadataUsage? DecodeUsageStrict(uint encoded, ulong va)
    {
        var encodedType = (encoded & 0xE000_0000u) >> 29;
        var type = (MetadataUsageType)encodedType;
        if (_meta.MetadataVersion >= 106.1f && type > MetadataUsageType.TypeInfo)
            type += 1;

        if (type is < MetadataUsageType.TypeInfo or > MetadataUsageType.MethodRef)
            return null;

        var decodedIndex = (encoded & 0x1FFF_FFFFu) >> 1;
        var expected = (encodedType << 29) | (decodedIndex << 1) | 1u;
        return encoded != expected ? null : new MetadataUsage(type, va, decodedIndex, _ctx);
    }

    private void RecordMetadataUsage(
        MetadataUsage mu,
        ulong rva,
        HashSet<ulong> seenRvas,
        List<KunaStringEntry> strings,
        List<KunaMetadataEntry> metadata,
        List<KunaMetadataMethodEntry> metadataMethods)
    {
        if (!seenRvas.Add(rva))
            return;

        try
        {
            switch (mu.Type)
            {
                case MetadataUsageType.StringLiteral:
                    strings.Add(new KunaStringEntry
                    {
                        Rva = rva,
                        Value = mu.AsLiteral(),
                        Id = mu.RawValue,
                    });
                    break;

                case MetadataUsageType.TypeInfo:
                {
                    var t = mu.AsType();
                    var cBase = _namer.TypeToCBaseName(t);
                    metadata.Add(new KunaMetadataEntry
                    {
                        Rva = rva,
                        Name = $"{cBase}_TypeInfo",
                        Kind = "TypeInfo",
                        CType = _namer.TypeToClassCType(t),
                    });
                    break;
                }

                case MetadataUsageType.Type:
                {
                    var t = mu.AsType();
                    var cBase = _namer.TypeToCBaseName(t);
                    metadata.Add(new KunaMetadataEntry
                    {
                        Rva = rva,
                        Name = $"{cBase}_var",
                        Kind = "Il2CppType",
                        CType = "Il2CppType*",
                    });
                    break;
                }

                case MetadataUsageType.FieldInfo:
                {
                    var fieldRef = _meta.fieldRefs[mu.RawValue];
                    var f = fieldRef.FieldDefinition;
                    var td = fieldRef.DeclaringTypeDefinition;
                    var name = $"{Il2CppTypeNamer.SanitizeIdent(td?.FullName ?? "Type")}_{Il2CppTypeNamer.SanitizeIdent(f?.Name ?? "field")}_FieldInfo";
                    metadata.Add(new KunaMetadataEntry
                    {
                        Rva = rva,
                        Name = name,
                        Kind = "FieldInfo",
                        CType = "FieldInfo*",
                    });
                    break;
                }

                case MetadataUsageType.MethodDef:
                {
                    var md = mu.AsMethod();
                    var mrva = md.MethodPointer > _imageBase ? _bin.GetRva(md.MethodPointer) : 0;
                    metadataMethods.Add(new KunaMetadataMethodEntry
                    {
                        Rva = rva,
                        Name = $"Method${md.DeclaringType?.FullName}.{md.Name}",
                        MethodRva = mrva,
                    });
                    break;
                }

                case MetadataUsageType.MethodRef:
                {
                    var mr = mu.AsGenericMethodRef();
                    var ptr = _methodSpecPointers.TryGetValue(unchecked((int)mu.RawValue), out var specPtr)
                        ? specPtr
                        : mr.GenericVariantPtr;
                    var mrva = ptr > _imageBase ? _bin.GetRva(ptr) : 0;
                    metadataMethods.Add(new KunaMetadataMethodEntry
                    {
                        Rva = rva,
                        Name = $"Method${mr}",
                        MethodRva = mrva,
                    });
                    break;
                }
            }
        }
        catch
        {
            // Ignore corrupted metadata usage slot
        }
    }
}
