using System.Globalization;
using System.Reflection;
using LibCpp2IL;
using LibCpp2IL.Metadata;
using LibCpp2IL.Reflection;
using Microsoft.Data.Sqlite;
using Sfm.Common.Services;
using Sfm.Common.Services.Il2Cpp;

namespace Sfm.Il2Cpp.Services;

internal sealed record SqliteBuildCounts(
    int Assemblies,
    int Types,
    int Fields,
    int Methods,
    int FunctionRanges);

internal sealed class Il2CppSqliteWriter(
    Il2CppMetadata meta,
    Il2CppBinary bin,
    Il2CppTypeNamer namer,
    ulong imageBase)
{
    private readonly Il2CppMetadata _meta = meta;
    private readonly Il2CppBinary _bin = bin;
    private readonly Il2CppTypeNamer _namer = namer;
    private readonly long _imageBase = unchecked((long)imageBase);

    public SqliteBuildCounts Write(
        string outputPath,
        KunaMetadataBundle bundle,
        IReadOnlyList<ulong> pePdataStarts)
    {
        var rvaToName = new Dictionary<long, string>();
        foreach (var method in bundle.Methods)
            rvaToName.TryAdd(unchecked((long)method.Rva), method.Name);

        var rangeStarts = new SortedSet<long>();
        foreach (var addr in bundle.Addresses)
            rangeStarts.Add(unchecked((long)addr));
        foreach (var start in pePdataStarts)
            rangeStarts.Add(unchecked((long)start));

        var sortedStarts = rangeStarts.ToList();
        var functionRangeCount = Math.Max(0, sortedStarts.Count - 1);

        var assembliesCount = 0;
        var typesCount = 0;
        var fieldsCount = 0;
        var methodsCount = 0;

        SqliteIndexHelper.BuildAtomic(outputPath, Il2CppSchema.CreateTablesSql, (conn, tx) =>
        {
            IndexTypes(
                conn,
                tx,
                out assembliesCount,
                out typesCount,
                out fieldsCount,
                out methodsCount);
            InsertScriptMethods(conn, tx, bundle.Methods);
            InsertFunctionRanges(conn, tx, sortedStarts, rvaToName);
            var stringsCount = InsertStrings(conn, tx, bundle.Strings);
            InsertScriptMetadata(conn, tx, bundle.Metadata);
            InsertScriptMetadataMethods(conn, tx, bundle.MetadataMethods);

            SqliteIndexHelper.ExecuteNonQuery(conn, Il2CppSchema.CreateIndexesSql, tx);

            SqliteIndexHelper.InsertMeta(conn, tx,
            [
                ("image_base", _imageBase.ToString(CultureInfo.InvariantCulture)),
                ("image_base_hex", FormatHex(_imageBase)),
                ("count_assemblies", assembliesCount.ToString(CultureInfo.InvariantCulture)),
                ("count_types", typesCount.ToString(CultureInfo.InvariantCulture)),
                ("count_fields", fieldsCount.ToString(CultureInfo.InvariantCulture)),
                ("count_methods", methodsCount.ToString(CultureInfo.InvariantCulture)),
                ("count_script_methods", bundle.Methods.Count.ToString(CultureInfo.InvariantCulture)),
                ("count_function_ranges", functionRangeCount.ToString(CultureInfo.InvariantCulture)),
                ("count_strings", stringsCount.ToString(CultureInfo.InvariantCulture)),
                ("count_script_metadata", bundle.Metadata.Count.ToString(CultureInfo.InvariantCulture)),
                ("count_script_metadata_methods", bundle.MetadataMethods.Count.ToString(CultureInfo.InvariantCulture)),
            ]);
        });

        return new SqliteBuildCounts(
            assembliesCount,
            typesCount,
            fieldsCount,
            methodsCount,
            functionRangeCount);
    }

    private void IndexTypes(
        SqliteConnection conn,
        SqliteTransaction tx,
        out int assembliesCount,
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

        var assemblies = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        typesCount = 0;
        fieldsCount = 0;
        methodsCount = 0;

        // Walk top-level types per assembly (nested types are indexed recursively so enclosing_type_id is valid)
        foreach (var img in _meta.imageDefinitions.OrderBy(i => i.Name, StringComparer.Ordinal))
        {
            var imageName = img.Name ?? string.Empty;
            if (string.IsNullOrEmpty(imageName))
                continue;
            assemblies.Add(imageName);

            foreach (var top in img.Types)
            {
                if (top.DeclaringType is not null)
                    continue;
                if (string.Equals(top.Name, "<Module>", StringComparison.Ordinal))
                    continue;

                IndexTypeRecursive(
                    top,
                    imageName,
                    outerNamespace: top.Namespace ?? string.Empty,
                    nestedPrefix: null,
                    enclosingTypeId: null,
                    insertType, ptImg, ptNs, ptName, ptKind, ptEnc, ptEnumBytes, ptDecl,
                    insertField, pfTid, pfName, pfTname, pfOff, pfOffHex, pfStatic, pfConst, pfPriv, pfInt, pfConstVal, pfDecl,
                    insertMethod, pmTid, pmName, pmStatic, pmPriv, pmPCount, pmRva, pmRvaHex, pmFoff, pmVa, pmVaHex, pmSlot, pmDecl,
                    ref typesCount, ref fieldsCount, ref methodsCount);
            }
        }

        assembliesCount = assemblies.Count;
    }

    private void IndexTypeRecursive(
        Il2CppTypeDefinition type,
        string image,
        string outerNamespace,
        string? nestedPrefix,
        long? enclosingTypeId,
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
        var rawName = type.Name ?? string.Empty;
        if (string.IsNullOrEmpty(rawName))
            return;

        var displayName = Il2CppTypeNamer.FormatTypeDisplayName(type);
        var fullLocalName = nestedPrefix is null ? displayName : $"{nestedPrefix}.{displayName}";
        var kind = ClassifyTypeKind(type);
        var decl = FormatTypeDeclaration(type, fullLocalName, kind);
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

        if (type.FieldInfos is { } fis)
        {
            foreach (var fi in fis)
            {
                var fname = fi.Field.Name ?? string.Empty;
                if (string.IsNullOrEmpty(fname))
                    continue;
                if (type.IsEnumType && string.Equals(fname, "value__", StringComparison.Ordinal))
                    continue;

                var isStatic = (fi.Attributes & FieldAttributes.Static) != 0;
                var isConst = (fi.Attributes & FieldAttributes.Literal) != 0;
                var access = fi.Attributes & FieldAttributes.FieldAccessMask;
                long? offset = !isConst && fi.FieldOffset >= 0 ? fi.FieldOffset : null;
                var constVal = type.IsEnumType && isConst && fi.DefaultValue is not null
                    ? KunaBundleCollector.TryConvertEnumInteger(fi.DefaultValue)
                    : null;

                var fTypeName = "object";
                try
                {
                    fTypeName = Il2CppTypeNamer.FormatCSharpType(_bin.GetType(fi.Field.typeIndex));
                }
                catch
                {
                    // Keep fallback
                }

                pfTid.Value = typeId;
                pfName.Value = fname;
                pfTname.Value = fTypeName;
                pfOff.Value = offset is { } off ? off : DBNull.Value;
                pfOffHex.Value = offset is { } offHex ? FormatHex(offHex) : DBNull.Value;
                pfStatic.Value = isStatic ? 1 : 0;
                pfConst.Value = isConst ? 1 : 0;
                pfPriv.Value = access == FieldAttributes.Private ? 1 : 0;
                pfInt.Value = access == FieldAttributes.Assembly ? 1 : 0;
                pfConstVal.Value = constVal is { } cv ? cv : DBNull.Value;
                pfDecl.Value = FormatFieldDeclaration(fi, fname, fTypeName, type.IsEnumType, constVal);
                insertField.ExecuteNonQuery();
                fieldsCount++;
            }
        }

        if (type.Methods is { } methods)
        {
            foreach (var md in methods)
            {
                var mName = md.Name ?? string.Empty;
                if (string.IsNullOrEmpty(mName))
                    continue;

                long? rva = null;
                long? fileOffset = null;
                long? va = null;
                if (!KunaBundleCollector.IsOpenGeneric(md, type))
                {
                    try
                    {
                        var ptr = md.MethodPointer;
                        if (ptr > (ulong)_imageBase)
                        {
                            var rawRva = _bin.GetRva(ptr);
                            rva = unchecked((long)rawRva);
                            va = unchecked((long)ptr);
                            var fo = _bin.MapVirtualAddressToRaw(ptr, throwOnError: false);
                            if (fo >= 0)
                                fileOffset = fo;
                        }
                    }
                    catch
                    {
                        // Abstract / stripped method
                    }
                }

                int? slot = md.slot != ushort.MaxValue ? md.slot : null;
                var access = md.Attributes & MethodAttributes.MemberAccessMask;
                var isStatic = (md.Attributes & MethodAttributes.Static) != 0 ||
                               string.Equals(mName, ".cctor", StringComparison.Ordinal);

                pmTid.Value = typeId;
                pmName.Value = mName;
                pmStatic.Value = isStatic ? 1 : 0;
                pmPriv.Value = access == MethodAttributes.Private ? 1 : 0;
                pmPCount.Value = md.parameterCount;
                pmRva.Value = rva is { } rv ? rv : DBNull.Value;
                pmRvaHex.Value = rva is { } rvh ? FormatHex(rvh) : DBNull.Value;
                pmFoff.Value = fileOffset is { } foVal ? foVal : DBNull.Value;
                pmVa.Value = va is { } v ? v : DBNull.Value;
                pmVaHex.Value = va is { } vh ? FormatHex(vh) : DBNull.Value;
                pmSlot.Value = slot is { } sl ? sl : DBNull.Value;
                pmDecl.Value = FormatMethodDeclaration(md, mName, isStatic);
                insertMethod.ExecuteNonQuery();
                methodsCount++;
            }
        }

        if (type.NestedTypes is { } nestedTypes)
        {
            foreach (var nested in nestedTypes)
            {
                IndexTypeRecursive(
                    nested,
                    image,
                    outerNamespace,
                    fullLocalName,
                    typeId,
                    insertType, ptImg, ptNs, ptName, ptKind, ptEnc, ptEnumBytes, ptDecl,
                    insertField, pfTid, pfName, pfTname, pfOff, pfOffHex, pfStatic, pfConst, pfPriv, pfInt, pfConstVal, pfDecl,
                    insertMethod, pmTid, pmName, pmStatic, pmPriv, pmPCount, pmRva, pmRvaHex, pmFoff, pmVa, pmVaHex, pmSlot, pmDecl,
                    ref typesCount, ref fieldsCount, ref methodsCount);
            }
        }
    }

    private void InsertScriptMethods(SqliteConnection conn, SqliteTransaction tx, List<KunaMethodEntry> methods)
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
            var rva = unchecked((long)m.Rva);
            var va = _imageBase + rva;
            pRva.Value = rva;
            pRvaHex.Value = FormatHex(rva);
            pVa.Value = va;
            pVaHex.Value = FormatHex(va);
            pName.Value = m.Name;
            pSig.Value = m.Signature;
            pTsig.Value = string.Empty;
            cmd.ExecuteNonQuery();
        }
    }

    private void InsertFunctionRanges(
        SqliteConnection conn,
        SqliteTransaction tx,
        List<long> sortedStarts,
        Dictionary<long, string> rvaToName)
    {
        if (sortedStarts.Count < 2)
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

        for (var i = 0; i < sortedStarts.Count - 1; i++)
        {
            var startRva = sortedStarts[i];
            var endRva = sortedStarts[i + 1];
            pSrva.Value = startRva;
            pErva.Value = endRva;
            pSva.Value = _imageBase + startRva;
            pEva.Value = _imageBase + endRva;
            pName.Value = rvaToName.TryGetValue(startRva, out var name) ? name : DBNull.Value;
            cmd.ExecuteNonQuery();
        }
    }

    private int InsertStrings(SqliteConnection conn, SqliteTransaction tx, List<KunaStringEntry> strings)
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

        var seenIds = new HashSet<long>();
        foreach (var s in strings)
        {
            var id = unchecked((long)s.Id);
            if (!seenIds.Add(id))
                continue;
            var rva = unchecked((long)s.Rva);
            var va = _imageBase + rva;
            pId.Value = id;
            pRva.Value = rva;
            pRvaHex.Value = FormatHex(rva);
            pVa.Value = va;
            pVaHex.Value = FormatHex(va);
            pVal.Value = s.Value;
            cmd.ExecuteNonQuery();
        }

        return seenIds.Count;
    }

    private void InsertScriptMetadata(SqliteConnection conn, SqliteTransaction tx, List<KunaMetadataEntry> items)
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
            var rva = unchecked((long)md.Rva);
            var va = _imageBase + rva;
            pRva.Value = rva;
            pRvaHex.Value = FormatHex(rva);
            pVa.Value = va;
            pVaHex.Value = FormatHex(va);
            pName.Value = md.Name;
            pSig.Value = string.IsNullOrEmpty(md.CType) ? DBNull.Value : md.CType;
            cmd.ExecuteNonQuery();
        }
    }

    private void InsertScriptMetadataMethods(
        SqliteConnection conn,
        SqliteTransaction tx,
        List<KunaMetadataMethodEntry> items)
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
            var rva = unchecked((long)mm.Rva);
            var va = _imageBase + rva;
            var mrva = unchecked((long)mm.MethodRva);
            pRva.Value = rva;
            pRvaHex.Value = FormatHex(rva);
            pVa.Value = va;
            pVaHex.Value = FormatHex(va);
            pName.Value = mm.Name;
            pMrva.Value = mrva;
            pMva.Value = _imageBase + mrva;
            cmd.ExecuteNonQuery();
        }
    }

    private static string ClassifyTypeKind(Il2CppTypeDefinition td)
    {
        if (td.IsInterface)
            return "interface";
        if (td.IsEnumType)
            return "enum";
        if (td.IsValueType)
            return "struct";
        try
        {
            var baseName = td.BaseType?.baseType?.FullName;
            if (baseName is "System.MulticastDelegate" or "System.Delegate")
                return "delegate";
        }
        catch
        {
            // Ignore malformed base type
        }

        return "class";
    }

    private static string FormatTypeDeclaration(Il2CppTypeDefinition td, string fullLocalName, string kind)
    {
        var vis = (td.Attributes & TypeAttributes.VisibilityMask) switch
        {
            TypeAttributes.Public or TypeAttributes.NestedPublic => "public",
            TypeAttributes.NestedPrivate => "private",
            TypeAttributes.NestedFamily => "protected",
            TypeAttributes.NestedFamORAssem => "protected internal",
            TypeAttributes.NestedFamANDAssem => "private protected",
            _ => "internal",
        };

        var mods = new List<string> { vis };
        if (kind == "class")
        {
            var isAbstract = (td.Attributes & TypeAttributes.Abstract) != 0;
            var isSealed = (td.Attributes & TypeAttributes.Sealed) != 0;
            if (isAbstract && isSealed)
                mods.Add("static");
            else if (isAbstract)
                mods.Add("abstract");
            else if (isSealed)
                mods.Add("sealed");
        }

        mods.Add(kind);
        mods.Add(fullLocalName);

        var baseParts = new List<string>();
        try
        {
            if (kind == "class" && td.RawBaseType is { } bt)
            {
                var btName = Il2CppTypeNamer.FormatCSharpType(bt);
                if (!string.IsNullOrEmpty(btName) && btName is not ("object" or "System.Object"))
                    baseParts.Add(btName);
            }

            if (td.RawInterfaces is { Length: > 0 } ifaces)
            {
                foreach (var iface in ifaces)
                    baseParts.Add(Il2CppTypeNamer.FormatCSharpType(iface));
            }
        }
        catch
        {
            // Keep declaration without malformed base/interface list
        }

        var header = string.Join(" ", mods);
        return baseParts.Count > 0 ? $"{header} : {string.Join(", ", baseParts)}" : header;
    }

    private int? GetEnumUnderlyingNBytes(Il2CppTypeDefinition td)
    {
        if (!td.IsEnumType)
            return null;
        try
        {
            return _namer.EstimateSizeOfType(td.EnumUnderlyingType);
        }
        catch
        {
            return 4;
        }
    }

    private static string FormatFieldDeclaration(
        Il2CppFieldReflectionData fi,
        string name,
        string typeName,
        bool isEnum,
        long? enumVal)
    {
        if (isEnum && enumVal is { } ev)
            return $"{name} = {ev.ToString(CultureInfo.InvariantCulture)}";

        var vis = (fi.Attributes & FieldAttributes.FieldAccessMask) switch
        {
            FieldAttributes.Public => "public",
            FieldAttributes.Private => "private",
            FieldAttributes.Family => "protected",
            FieldAttributes.FamORAssem => "protected internal",
            FieldAttributes.FamANDAssem => "private protected",
            _ => "internal",
        };
        var mods = new List<string> { vis };
        if ((fi.Attributes & FieldAttributes.Literal) != 0)
        {
            mods.Add("const");
        }
        else
        {
            if ((fi.Attributes & FieldAttributes.Static) != 0)
                mods.Add("static");
            if ((fi.Attributes & FieldAttributes.InitOnly) != 0)
                mods.Add("readonly");
        }

        mods.Add(typeName);
        mods.Add($"{name};");
        return string.Join(" ", mods);
    }

    private string FormatMethodDeclaration(Il2CppMethodDefinition md, string name, bool isStatic)
    {
        var vis = (md.Attributes & MethodAttributes.MemberAccessMask) switch
        {
            MethodAttributes.Public => "public",
            MethodAttributes.Private => "private",
            MethodAttributes.Family => "protected",
            MethodAttributes.FamORAssem => "protected internal",
            MethodAttributes.FamANDAssem => "private protected",
            _ => "internal",
        };
        var mods = new List<string> { vis };
        if (isStatic)
            mods.Add("static");
        else if ((md.Attributes & MethodAttributes.Abstract) != 0)
            mods.Add("abstract");
        else if ((md.Attributes & MethodAttributes.Virtual) != 0 && (md.Attributes & MethodAttributes.Final) == 0)
            mods.Add("virtual");

        var retType = "void";
        try
        {
            if (md.RawReturnType is not null)
                retType = Il2CppTypeNamer.FormatCSharpType(md.RawReturnType);
        }
        catch
        {
            // Keep void fallback
        }

        mods.Add(retType);

        var genericSuffix = string.Empty;
        if (md.GenericContainer is { genericParameterCount: > 0 } mgc)
        {
            var gpNames = mgc.GenericParameters.Select(p => p.Name ?? "T");
            genericSuffix = $"<{string.Join(", ", gpNames)}>";
        }

        var paramParts = new List<string>();
        if (md.InternalParameterData is { } pdefs)
        {
            for (var i = 0; i < pdefs.Length; i++)
            {
                var pd = pdefs[i];
                var pType = "object";
                try
                {
                    var pt = _bin.GetType(pd.typeIndex);
                    var rawType = Il2CppTypeNamer.FormatCSharpType(pt);
                    var paramAttrs = (ParameterAttributes)pt.Attrs;
                    var isOutOnly = pt.Byref == 1 && (paramAttrs & ParameterAttributes.Out) != 0 &&
                                    (paramAttrs & ParameterAttributes.In) == 0;
                    pType = isOutOnly && rawType.StartsWith("ref ", StringComparison.Ordinal)
                        ? $"out {rawType[4..]}"
                        : rawType;
                }
                catch
                {
                    // Keep object fallback
                }

                var pName = pd.nameIndex >= 0 ? _meta.GetStringFromIndex(pd.nameIndex) : $"arg{i}";
                if (string.IsNullOrEmpty(pName))
                    pName = $"arg{i}";
                paramParts.Add($"{pType} {pName}");
            }
        }

        return $"{string.Join(" ", mods)} {name}{genericSuffix}({string.Join(", ", paramParts)})";
    }

    public static string FormatHex(long value) => $"0x{value:X}";
}
