using System.Globalization;
using AsmResolver.DotNet;
using AsmResolver.DotNet.Signatures;
using AsmResolver.PE.DotNet.Metadata.Tables;
using JetBrains.Annotations;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;
using Sfm.Common.Services.Serialization;
using Sfm.Tools.Services.Mono;
using Sfm.Tools.Services.Roslyn;

namespace Sfm.Tools.Services.Il2Cpp;

[UsedImplicitly(ImplicitUseTargetFlags.WithMembers)]
public sealed record Il2CppIndexBuildSummary(
    string OutputPath,
    string ImageBaseHex,
    int Assemblies,
    int Types,
    int Fields,
    int Methods,
    int ScriptMethods,
    int FunctionRanges,
    int Strings,
    int ScriptMetadata,
    int ScriptMetadataMethods);

public sealed class Il2CppMetadataIndexBuilder(
    ReferenceModuleLoader moduleLoader,
    SerializationService serializer,
    ILogger<Il2CppMetadataIndexBuilder> logger)
{
    private const string DummyAttrNamespace = "Il2CppDummyDll";
    private const string DummyAttrAssembly = "Il2CppDummyDll.dll";

    private readonly ReferenceModuleLoader _moduleLoader = moduleLoader;
    private readonly SerializationService _serializer = serializer;
    private readonly ILogger<Il2CppMetadataIndexBuilder> _logger = logger;

    public Il2CppIndexBuildSummary Build(string dataDir, string? outputPath = null)
    {
        var fullDataDir = Path.GetFullPath(dataDir);
        var scriptJsonPath = Path.Combine(fullDataDir, "script.json");
        var dummyDllDir = Path.Combine(fullDataDir, "DummyDll");
        var stringLiteralPath = Path.Combine(fullDataDir, "stringliteral.json");

        if (!File.Exists(scriptJsonPath))
            throw new FileNotFoundException($"Missing required input: '{scriptJsonPath}'.", scriptJsonPath);
        if (!Directory.Exists(dummyDllDir))
            throw new DirectoryNotFoundException($"Missing required DummyDll directory: '{dummyDllDir}'.");

        var fullOutput = Path.GetFullPath(string.IsNullOrWhiteSpace(outputPath)
            ? Path.Combine(fullDataDir, "il2cpp.sqlite")
            : outputPath);

        var scriptData = _serializer.DeserializeJson<Il2CppScriptJson>(File.ReadAllText(scriptJsonPath));
        var loadedModules = LoadDummyModules(dummyDllDir);
        var imageBase = DetectImageBase(loadedModules);

        var scriptMethods = scriptData.ScriptMethod ?? [];
        var scriptStrings = scriptData.ScriptString ?? [];
        var scriptMetadata = scriptData.ScriptMetadata ?? [];
        var scriptMetadataMethods = scriptData.ScriptMetadataMethod ?? [];
        var addresses = scriptData.Addresses ?? [];

        if (scriptStrings.Count == 0 && File.Exists(stringLiteralPath))
        {
            var rawLiterals = _serializer.DeserializeJson<List<Il2CppStringLiteralJson>>(
                File.ReadAllText(stringLiteralPath));
            scriptStrings = rawLiterals
                .Select(item => new Il2CppScriptStringJson(ParseHexAddress(item.Address), item.Value))
                .ToList();
        }

        var rvaToName = new Dictionary<long, string>();
        foreach (var method in scriptMethods)
        {
            if (method.Name is not null)
                rvaToName.TryAdd(method.Address, method.Name);
        }

        var functionRangeCount = Math.Max(0, addresses.Count - 1);
        var typesCount = 0;
        var fieldsCount = 0;
        var methodsCount = 0;

        SqliteIndexHelper.BuildAtomic(fullOutput, Il2CppSchema.CreateTablesSql, (conn, tx) =>
        {
            IndexDummyModules(
                conn, tx, loadedModules, imageBase,
                out typesCount, out fieldsCount, out methodsCount);
            InsertScriptMethods(conn, tx, scriptMethods, imageBase);
            InsertFunctionRanges(conn, tx, addresses, rvaToName, imageBase);
            InsertStrings(conn, tx, scriptStrings, imageBase);
            InsertScriptMetadata(conn, tx, scriptMetadata, imageBase);
            InsertScriptMetadataMethods(conn, tx, scriptMetadataMethods, imageBase);

            SqliteIndexHelper.ExecuteNonQuery(conn, Il2CppSchema.CreateIndexesSql, tx);

            SqliteIndexHelper.InsertMeta(conn, tx, new (string Key, string Value)[]
            {
                ("image_base", imageBase.ToString(CultureInfo.InvariantCulture)),
                ("image_base_hex", FormatHex(imageBase)),
                ("count_assemblies", loadedModules.Count.ToString(CultureInfo.InvariantCulture)),
                ("count_types", typesCount.ToString(CultureInfo.InvariantCulture)),
                ("count_fields", fieldsCount.ToString(CultureInfo.InvariantCulture)),
                ("count_methods", methodsCount.ToString(CultureInfo.InvariantCulture)),
                ("count_script_methods", scriptMethods.Count.ToString(CultureInfo.InvariantCulture)),
                ("count_function_ranges", functionRangeCount.ToString(CultureInfo.InvariantCulture)),
                ("count_strings", scriptStrings.Count.ToString(CultureInfo.InvariantCulture)),
                ("count_script_metadata", scriptMetadata.Count.ToString(CultureInfo.InvariantCulture)),
                ("count_script_metadata_methods", scriptMetadataMethods.Count.ToString(CultureInfo.InvariantCulture)),
            });
        });

        var summary = new Il2CppIndexBuildSummary(
            fullOutput,
            FormatHex(imageBase),
            loadedModules.Count,
            typesCount,
            fieldsCount,
            methodsCount,
            scriptMethods.Count,
            functionRangeCount,
            scriptStrings.Count,
            scriptMetadata.Count,
            scriptMetadataMethods.Count);

        _logger.LogInformation(
            "Built {OutputPath}: {Assemblies} assemblies, {Types} types, {Fields} fields, {Methods} methods, {ScriptMethods} script_methods, {Strings} strings",
            summary.OutputPath, summary.Assemblies, summary.Types, summary.Fields, summary.Methods, summary.ScriptMethods, summary.Strings);

        return summary;
    }

    private List<(string Image, ModuleDefinition Module)> LoadDummyModules(string dummyDllDir)
    {
        var modules = new List<(string Image, ModuleDefinition Module)>();
        foreach (var dllPath in Directory.EnumerateFiles(dummyDllDir, "*.dll").OrderBy(p => p, StringComparer.Ordinal))
        {
            var image = Path.GetFileName(dllPath);
            if (string.Equals(image, DummyAttrAssembly, StringComparison.OrdinalIgnoreCase))
                continue;

            try
            {
                modules.Add((image, _moduleLoader.Load(dllPath)));
            }
            catch (Exception ex)
            {
                _logger.LogDebug("Skipping non-managed DLL '{Image}': {Error}", image, ex.Message);
            }
        }

        if (modules.Count == 0)
            throw new InvalidDataException($"No managed DummyDll assemblies found in '{dummyDllDir}'.");

        return modules;
    }

    private static long DetectImageBase(List<(string Image, ModuleDefinition Module)> modules)
    {
        foreach (var (_, module) in modules)
        {
            foreach (var type in EnumerateAllTypes(module.TopLevelTypes))
            {
                foreach (var method in type.Methods)
                {
                    var (rva, _, va, _) = ReadMethodAddress(method);
                    if (rva is { } r && va is { } v && v > r)
                        return v - r;
                }
            }
        }

        return Il2CppSchema.DefaultImageBase;
    }

    private static IEnumerable<TypeDefinition> EnumerateAllTypes(IEnumerable<TypeDefinition> types)
    {
        foreach (var type in types)
        {
            yield return type;
            foreach (var nested in EnumerateAllTypes(type.NestedTypes))
                yield return nested;
        }
    }

    private static void IndexDummyModules(
        SqliteConnection conn,
        SqliteTransaction tx,
        List<(string Image, ModuleDefinition Module)> modules,
        long imageBase,
        out int typesCount,
        out int fieldsCount,
        out int methodsCount)
    {
        using var insertType = conn.CreateCommand();
        insertType.Transaction = tx;
        insertType.CommandText = """
            INSERT INTO types (image, namespace, name, kind, enclosing_type_id, enum_underlying_nbytes, declaration)
            VALUES ($img, $ns, $name, $kind, $enc, $enumBytes, $decl);
            SELECT last_insert_rowid();
            """;
        var ptImg = insertType.Parameters.Add("$img", SqliteType.Text);
        var ptNs = insertType.Parameters.Add("$ns", SqliteType.Text);
        var ptName = insertType.Parameters.Add("$name", SqliteType.Text);
        var ptKind = insertType.Parameters.Add("$kind", SqliteType.Text);
        var ptEnc = insertType.Parameters.Add("$enc", SqliteType.Integer);
        var ptEnumBytes = insertType.Parameters.Add("$enumBytes", SqliteType.Integer);
        var ptDecl = insertType.Parameters.Add("$decl", SqliteType.Text);

        using var insertField = conn.CreateCommand();
        insertField.Transaction = tx;
        insertField.CommandText = """
            INSERT INTO fields (type_id, name, type_name, offset, offset_hex, is_static, is_const, is_private, is_internal, const_value, declaration)
            VALUES ($tid, $name, $tname, $off, $offHex, $isStatic, $isConst, $isPriv, $isInt, $constVal, $decl);
            """;
        var pfTid = insertField.Parameters.Add("$tid", SqliteType.Integer);
        var pfName = insertField.Parameters.Add("$name", SqliteType.Text);
        var pfTname = insertField.Parameters.Add("$tname", SqliteType.Text);
        var pfOff = insertField.Parameters.Add("$off", SqliteType.Integer);
        var pfOffHex = insertField.Parameters.Add("$offHex", SqliteType.Text);
        var pfStatic = insertField.Parameters.Add("$isStatic", SqliteType.Integer);
        var pfConst = insertField.Parameters.Add("$isConst", SqliteType.Integer);
        var pfPriv = insertField.Parameters.Add("$isPriv", SqliteType.Integer);
        var pfInt = insertField.Parameters.Add("$isInt", SqliteType.Integer);
        var pfConstVal = insertField.Parameters.Add("$constVal", SqliteType.Integer);
        var pfDecl = insertField.Parameters.Add("$decl", SqliteType.Text);
        insertField.Prepare();

        using var insertMethod = conn.CreateCommand();
        insertMethod.Transaction = tx;
        insertMethod.CommandText = """
            INSERT INTO methods (type_id, name, is_static, is_private, param_count, rva, rva_hex, file_offset, va, va_hex, slot, declaration)
            VALUES ($tid, $name, $isStatic, $isPriv, $pCount, $rva, $rvaHex, $foff, $va, $vaHex, $slot, $decl);
            """;
        var pmTid = insertMethod.Parameters.Add("$tid", SqliteType.Integer);
        var pmName = insertMethod.Parameters.Add("$name", SqliteType.Text);
        var pmStatic = insertMethod.Parameters.Add("$isStatic", SqliteType.Integer);
        var pmPriv = insertMethod.Parameters.Add("$isPriv", SqliteType.Integer);
        var pmPCount = insertMethod.Parameters.Add("$pCount", SqliteType.Integer);
        var pmRva = insertMethod.Parameters.Add("$rva", SqliteType.Integer);
        var pmRvaHex = insertMethod.Parameters.Add("$rvaHex", SqliteType.Text);
        var pmFoff = insertMethod.Parameters.Add("$foff", SqliteType.Integer);
        var pmVa = insertMethod.Parameters.Add("$va", SqliteType.Integer);
        var pmVaHex = insertMethod.Parameters.Add("$vaHex", SqliteType.Text);
        var pmSlot = insertMethod.Parameters.Add("$slot", SqliteType.Integer);
        var pmDecl = insertMethod.Parameters.Add("$decl", SqliteType.Text);
        insertMethod.Prepare();

        typesCount = 0;
        fieldsCount = 0;
        methodsCount = 0;

        foreach (var (image, module) in modules)
        {
            foreach (var top in module.TopLevelTypes)
            {
                if (string.Equals(top.Name?.Value, "<Module>", StringComparison.Ordinal))
                    continue;

                IndexTypeRecursive(
                    top,
                    image,
                    outerNamespace: top.Namespace?.Value ?? string.Empty,
                    nestedPrefix: null,
                    enclosingTypeId: null,
                    imageBase,
                    insertType, ptImg, ptNs, ptName, ptKind, ptEnc, ptEnumBytes, ptDecl,
                    insertField, pfTid, pfName, pfTname, pfOff, pfOffHex, pfStatic, pfConst, pfPriv, pfInt, pfConstVal, pfDecl,
                    insertMethod, pmTid, pmName, pmStatic, pmPriv, pmPCount, pmRva, pmRvaHex, pmFoff, pmVa, pmVaHex, pmSlot, pmDecl,
                    ref typesCount, ref fieldsCount, ref methodsCount);
            }
        }
    }

    private static void IndexTypeRecursive(
        TypeDefinition type,
        string image,
        string outerNamespace,
        string? nestedPrefix,
        long? enclosingTypeId,
        long imageBase,
        SqliteCommand insertType, SqliteParameter ptImg, SqliteParameter ptNs, SqliteParameter ptName,
        SqliteParameter ptKind, SqliteParameter ptEnc, SqliteParameter ptEnumBytes, SqliteParameter ptDecl,
        SqliteCommand insertField, SqliteParameter pfTid, SqliteParameter pfName, SqliteParameter pfTname,
        SqliteParameter pfOff, SqliteParameter pfOffHex, SqliteParameter pfStatic, SqliteParameter pfConst,
        SqliteParameter pfPriv, SqliteParameter pfInt, SqliteParameter pfConstVal, SqliteParameter pfDecl,
        SqliteCommand insertMethod, SqliteParameter pmTid, SqliteParameter pmName, SqliteParameter pmStatic,
        SqliteParameter pmPriv, SqliteParameter pmPCount, SqliteParameter pmRva, SqliteParameter pmRvaHex,
        SqliteParameter pmFoff, SqliteParameter pmVa, SqliteParameter pmVaHex, SqliteParameter pmSlot,
        SqliteParameter pmDecl,
        ref int typesCount, ref int fieldsCount, ref int methodsCount)
    {
        var rawName = type.Name?.Value ?? string.Empty;
        if (string.IsNullOrEmpty(rawName))
            return;

        var displayName = MonoDeclarationFormatter.FormatTypeName(rawName, type.GenericParameters);
        var fullLocalName = nestedPrefix is null ? displayName : $"{nestedPrefix}.{displayName}";
        var kind = MonoDeclarationFormatter.ClassifyTypeKind(type);
        var decl = MonoDeclarationFormatter.FormatTypeDeclaration(type, fullLocalName, kind);
        var enumBytes = GetEnumUnderlyingNBytes(type);

        ptImg.Value = image;
        ptNs.Value = outerNamespace;
        ptName.Value = fullLocalName;
        ptKind.Value = kind;
        ptEnc.Value = enclosingTypeId is { } enc ? enc : DBNull.Value;
        ptEnumBytes.Value = enumBytes is { } eb ? eb : DBNull.Value;
        ptDecl.Value = decl;
        var typeId = (long)insertType.ExecuteScalar()!;
        typesCount++;

        foreach (var field in type.Fields)
        {
            var fname = field.Name?.Value ?? string.Empty;
            if (string.IsNullOrEmpty(fname))
                continue;
            if (type.IsEnum && string.Equals(fname, "value__", StringComparison.Ordinal))
                continue;

            var offset = TryReadFieldOffset(field);
            var access = field.Attributes & FieldAttributes.FieldAccessMask;
            var constVal = type.IsEnum ? TryReadEnumConstValue(field) : null;

            pfTid.Value = typeId;
            pfName.Value = fname;
            pfTname.Value = MonoDeclarationFormatter.FormatTypeSignature(field.Signature?.FieldType);
            pfOff.Value = offset is { } off ? off : DBNull.Value;
            pfOffHex.Value = offset is { } offHex ? FormatHex(offHex) : DBNull.Value;
            pfStatic.Value = field.IsStatic ? 1 : 0;
            pfConst.Value = field.IsLiteral ? 1 : 0;
            pfPriv.Value = access == FieldAttributes.Private ? 1 : 0;
            pfInt.Value = access == FieldAttributes.Assembly ? 1 : 0;
            pfConstVal.Value = constVal is { } cv ? cv : DBNull.Value;
            pfDecl.Value = MonoDeclarationFormatter.FormatFieldDeclaration(field, type.IsEnum);
            insertField.ExecuteNonQuery();
            fieldsCount++;
        }

        foreach (var method in type.Methods)
        {
            var mName = method.Name?.Value ?? string.Empty;
            if (string.IsNullOrEmpty(mName))
                continue;

            var (rva, fileOffset, va, slot) = ReadMethodAddress(method);
            if (va is null && rva is { } r)
                va = imageBase + r;

            var access = method.Attributes & MethodAttributes.MemberAccessMask;
            var isStatic = method.IsStatic || string.Equals(mName, ".cctor", StringComparison.Ordinal);

            pmTid.Value = typeId;
            pmName.Value = mName;
            pmStatic.Value = isStatic ? 1 : 0;
            pmPriv.Value = access == MethodAttributes.Private ? 1 : 0;
            pmPCount.Value = method.Parameters.Count;
            pmRva.Value = rva is { } rv ? rv : DBNull.Value;
            pmRvaHex.Value = rva is { } rvh ? FormatHex(rvh) : DBNull.Value;
            pmFoff.Value = fileOffset is { } fo ? fo : DBNull.Value;
            pmVa.Value = va is { } v ? v : DBNull.Value;
            pmVaHex.Value = va is { } vh ? FormatHex(vh) : DBNull.Value;
            pmSlot.Value = slot is { } sl ? sl : DBNull.Value;
            pmDecl.Value = MonoDeclarationFormatter.FormatMethodDeclaration(method);
            insertMethod.ExecuteNonQuery();
            methodsCount++;
        }

        foreach (var nested in type.NestedTypes)
        {
            IndexTypeRecursive(
                nested,
                image,
                outerNamespace,
                fullLocalName,
                typeId,
                imageBase,
                insertType, ptImg, ptNs, ptName, ptKind, ptEnc, ptEnumBytes, ptDecl,
                insertField, pfTid, pfName, pfTname, pfOff, pfOffHex, pfStatic, pfConst, pfPriv, pfInt, pfConstVal, pfDecl,
                insertMethod, pmTid, pmName, pmStatic, pmPriv, pmPCount, pmRva, pmRvaHex, pmFoff, pmVa, pmVaHex, pmSlot, pmDecl,
                ref typesCount, ref fieldsCount, ref methodsCount);
        }
    }

    private static int? GetEnumUnderlyingNBytes(TypeDefinition type)
    {
        if (!type.IsEnum)
            return null;

        var valueField = type.Fields.FirstOrDefault(
            f => !f.IsStatic && string.Equals(f.Name?.Value, "value__", StringComparison.Ordinal));
        return (valueField?.Signature?.FieldType as CorLibTypeSignature)?.ElementType switch
        {
            ElementType.I1 or ElementType.U1 => 1,
            ElementType.I2 or ElementType.U2 => 2,
            ElementType.I4 or ElementType.U4 => 4,
            ElementType.I8 or ElementType.U8 => 8,
            _ => 4,
        };
    }

    private static long? TryReadEnumConstValue(FieldDefinition field)
    {
        if (!field.IsLiteral || field.Constant?.Value?.Data is not { } bytes)
            return null;

        return field.Constant.Type switch
        {
            ElementType.I1 when bytes.Length >= 1 => (sbyte)bytes[0],
            ElementType.U1 when bytes.Length >= 1 => bytes[0],
            ElementType.I2 when bytes.Length >= 2 => BitConverter.ToInt16(bytes, 0),
            ElementType.U2 when bytes.Length >= 2 => BitConverter.ToUInt16(bytes, 0),
            ElementType.I4 when bytes.Length >= 4 => BitConverter.ToInt32(bytes, 0),
            ElementType.U4 when bytes.Length >= 4 => BitConverter.ToUInt32(bytes, 0),
            ElementType.I8 when bytes.Length >= 8 => BitConverter.ToInt64(bytes, 0),
            ElementType.U8 when bytes.Length >= 8 => unchecked((long)BitConverter.ToUInt64(bytes, 0)),
            _ => null,
        };
    }

    private static long? TryReadFieldOffset(FieldDefinition field)
    {
        foreach (var attr in field.CustomAttributes)
        {
            if (attr.Constructor?.DeclaringType is not { Namespace.Value: DummyAttrNamespace, Name.Value: "FieldOffsetAttribute" } ||
                attr.Signature is not { } sig)
            {
                continue;
            }

            foreach (var named in sig.NamedArguments)
            {
                if (string.Equals(named.MemberName?.Value, "Offset", StringComparison.Ordinal) &&
                    TryParseHexAddress(named.Argument.Element?.ToString(), out var offset))
                {
                    return offset;
                }
            }
        }

        return null;
    }

    private static (long? Rva, long? FileOffset, long? Va, int? Slot) ReadMethodAddress(MethodDefinition method)
    {
        foreach (var attr in method.CustomAttributes)
        {
            if (attr.Constructor?.DeclaringType is not { Namespace.Value: DummyAttrNamespace, Name.Value: "AddressAttribute" } ||
                attr.Signature is not { } sig)
            {
                continue;
            }

            long? rva = null;
            long? fileOffset = null;
            long? va = null;
            int? slot = null;
            foreach (var named in sig.NamedArguments)
            {
                var raw = named.Argument.Element?.ToString();
                switch (named.MemberName?.Value)
                {
                    case "RVA" when TryParseHexAddress(raw, out var parsedRva):
                        rva = parsedRva;
                        break;
                    case "Offset" when TryParseHexAddress(raw, out var parsedOff):
                        fileOffset = parsedOff;
                        break;
                    case "VA" when TryParseHexAddress(raw, out var parsedVa):
                        va = parsedVa;
                        break;
                    case "Slot" when int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsedSlot):
                        slot = parsedSlot;
                        break;
                }
            }

            return (rva, fileOffset, va, slot);
        }

        return (null, null, null, null);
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
            pName.Value = m.Name ?? string.Empty;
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
            pVal.Value = s.Value ?? string.Empty;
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
            pName.Value = md.Name ?? string.Empty;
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
            pName.Value = mm.Name ?? string.Empty;
            pMrva.Value = mm.MethodAddress;
            pMva.Value = imageBase + mm.MethodAddress;
            cmd.ExecuteNonQuery();
        }
    }

    private static string FormatHex(long value) => $"0x{value:X}";

    private static bool TryParseHexAddress(string? raw, out long value)
    {
        var span = (raw ?? string.Empty).AsSpan().Trim();
        if (span.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
            span = span[2..];
        return long.TryParse(span, NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out value);
    }

    private static long ParseHexAddress(string? raw)
    {
        if (!TryParseHexAddress(raw, out var value))
            throw new FormatException($"Invalid hex address '{raw}'.");
        return value;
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
        string? Name,
        string? Signature,
        string? TypeSignature);

    [UsedImplicitly(ImplicitUseTargetFlags.WithMembers)]
    private sealed record Il2CppScriptStringJson(long Address, string? Value);

    [UsedImplicitly(ImplicitUseTargetFlags.WithMembers)]
    private sealed record Il2CppScriptMetadataJson(long Address, string? Name, string? Signature);

    [UsedImplicitly(ImplicitUseTargetFlags.WithMembers)]
    private sealed record Il2CppScriptMetadataMethodJson(long Address, string? Name, long MethodAddress);

    [UsedImplicitly(ImplicitUseTargetFlags.WithMembers)]
    private sealed record Il2CppStringLiteralJson(string? Address, string? Value);
}
