using System.Text;
using AsmResolver.DotNet;
using AsmResolver.DotNet.Signatures;
using AsmResolver.PE.DotNet.Cil;
using AsmResolver.PE.DotNet.Metadata.Tables;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;

namespace Sfm.Tools.Commands.Reconstruction.Verification;

internal sealed record MonoIndexBuildSummary(
    string OutputPath,
    int AssembliesIndexed,
    int TypesIndexed,
    int FieldsIndexed,
    int MethodsIndexed,
    int StringsIndexed);

internal static class MonoMetadataIndexBuilder
{
    public static MonoIndexBuildSummary Build(
        string managedDir,
        string targetAssembly,
        string outputPath,
        ILogger logger)
    {
        var fullManagedDir = Path.GetFullPath(managedDir);
        if (!Directory.Exists(fullManagedDir))
            throw new DirectoryNotFoundException($"Managed directory not found: '{fullManagedDir}'.");

        var targetImage = $"{targetAssembly}.dll";
        if (!File.Exists(Path.Combine(fullManagedDir, targetImage)))
            throw new FileNotFoundException($"Target Mono assembly '{targetImage}' not found in '{fullManagedDir}'.");

        var fullOutput = Path.GetFullPath(outputPath);
        Directory.CreateDirectory(Path.GetDirectoryName(fullOutput)!);
        var tempOutput = $"{fullOutput}.{Guid.NewGuid():N}.tmp";

        var assembliesIndexed = 0;
        var typesIndexed = 0;
        var fieldsIndexed = 0;
        var methodsIndexed = 0;
        var stringsIndexed = 0;

        try
        {
            using (var conn = new SqliteConnection($"Data Source={tempOutput};Pooling=False"))
            {
                conn.Open();
                ExecuteNonQuery(conn, """
                    PRAGMA journal_mode = OFF;
                    PRAGMA synchronous = OFF;
                    CREATE TABLE types (
                        id INTEGER PRIMARY KEY,
                        image TEXT NOT NULL,
                        namespace TEXT NOT NULL,
                        name TEXT NOT NULL,
                        kind TEXT NOT NULL,
                        declaration TEXT NOT NULL
                    );
                    CREATE TABLE fields (
                        type_id INTEGER NOT NULL,
                        name TEXT NOT NULL,
                        is_static INTEGER NOT NULL,
                        is_const INTEGER NOT NULL,
                        declaration TEXT NOT NULL
                    );
                    CREATE TABLE methods (
                        type_id INTEGER NOT NULL,
                        token_hex TEXT NOT NULL,
                        name TEXT NOT NULL,
                        declaration TEXT NOT NULL
                    );
                    CREATE TABLE strings (
                        id INTEGER PRIMARY KEY,
                        method_label TEXT NOT NULL,
                        value TEXT NOT NULL
                    );
                    CREATE VIRTUAL TABLE fts_strings USING fts5(value, content='strings', content_rowid='id');
                    """);

                using var tx = conn.BeginTransaction();
                using var insertType = conn.CreateCommand();
                insertType.Transaction = tx;
                insertType.CommandText =
                    "INSERT INTO types (image, namespace, name, kind, declaration) VALUES ($img, $ns, $name, $kind, $decl); SELECT last_insert_rowid();";
                var pImg = insertType.Parameters.Add("$img", SqliteType.Text);
                var pNs = insertType.Parameters.Add("$ns", SqliteType.Text);
                var pName = insertType.Parameters.Add("$name", SqliteType.Text);
                var pKind = insertType.Parameters.Add("$kind", SqliteType.Text);
                var pDecl = insertType.Parameters.Add("$decl", SqliteType.Text);

                using var insertField = conn.CreateCommand();
                insertField.Transaction = tx;
                insertField.CommandText =
                    "INSERT INTO fields (type_id, name, is_static, is_const, declaration) VALUES ($tid, $name, $isStatic, $isConst, $decl);";
                var pfTid = insertField.Parameters.Add("$tid", SqliteType.Integer);
                var pfName = insertField.Parameters.Add("$name", SqliteType.Text);
                var pfStatic = insertField.Parameters.Add("$isStatic", SqliteType.Integer);
                var pfConst = insertField.Parameters.Add("$isConst", SqliteType.Integer);
                var pfDecl = insertField.Parameters.Add("$decl", SqliteType.Text);

                using var insertMethod = conn.CreateCommand();
                insertMethod.Transaction = tx;
                insertMethod.CommandText =
                    "INSERT INTO methods (type_id, token_hex, name, declaration) VALUES ($tid, $tok, $name, $decl);";
                var pmTid = insertMethod.Parameters.Add("$tid", SqliteType.Integer);
                var pmTok = insertMethod.Parameters.Add("$tok", SqliteType.Text);
                var pmName = insertMethod.Parameters.Add("$name", SqliteType.Text);
                var pmDecl = insertMethod.Parameters.Add("$decl", SqliteType.Text);

                using var insertString = conn.CreateCommand();
                insertString.Transaction = tx;
                insertString.CommandText =
                    "INSERT INTO strings (method_label, value) VALUES ($label, $val);";
                var psLabel = insertString.Parameters.Add("$label", SqliteType.Text);
                var psVal = insertString.Parameters.Add("$val", SqliteType.Text);

                foreach (var dllPath in Directory.EnumerateFiles(fullManagedDir, "*.dll").OrderBy(p => p, StringComparer.Ordinal))
                {
                    var image = Path.GetFileName(dllPath);
                    ModuleDefinition module;
                    try
                    {
                        module = AttributeContractVerifier.LoadReferenceModule(dllPath);
                    }
                    catch (Exception ex)
                    {
                        logger.LogDebug("Skipping non-managed DLL '{Image}': {Error}", image, ex.Message);
                        continue;
                    }

                    assembliesIndexed++;
                    var indexStrings = string.Equals(image, targetImage, StringComparison.OrdinalIgnoreCase);

                    foreach (var top in module.TopLevelTypes)
                    {
                        if (string.Equals(top.Name?.Value, "<Module>", StringComparison.Ordinal))
                            continue;

                        IndexTypeRecursive(
                            top,
                            image,
                            outerNamespace: top.Namespace?.Value ?? "",
                            nestedPrefix: null,
                            indexStrings,
                            insertType, pImg, pNs, pName, pKind, pDecl,
                            insertField, pfTid, pfName, pfStatic, pfConst, pfDecl,
                            insertMethod, pmTid, pmTok, pmName, pmDecl,
                            insertString, psLabel, psVal,
                            ref typesIndexed, ref fieldsIndexed, ref methodsIndexed, ref stringsIndexed);
                    }
                }

                ExecuteNonQuery(conn, """
                    INSERT INTO fts_strings(fts_strings) VALUES('rebuild');
                    CREATE INDEX idx_types_ns_name_img ON types(namespace, name, image);
                    CREATE INDEX idx_types_name ON types(name);
                    CREATE INDEX idx_types_kind ON types(kind);
                    CREATE INDEX idx_fields_type ON fields(type_id);
                    CREATE INDEX idx_fields_name ON fields(name);
                    CREATE INDEX idx_methods_type ON methods(type_id);
                    CREATE INDEX idx_methods_name ON methods(name);
                    """);
                tx.Commit();
            }

            File.Move(tempOutput, fullOutput, overwrite: true);
        }
        catch
        {
            if (File.Exists(tempOutput))
                File.Delete(tempOutput);
            throw;
        }

        logger.LogDebug(
            "Built Mono metadata index at {Path}: {Assemblies} assemblies, {Types} types, {Fields} fields, {Methods} methods, {Strings} strings",
            fullOutput, assembliesIndexed, typesIndexed, fieldsIndexed, methodsIndexed, stringsIndexed);

        return new MonoIndexBuildSummary(
            fullOutput, assembliesIndexed, typesIndexed, fieldsIndexed, methodsIndexed, stringsIndexed);
    }

    private static void IndexTypeRecursive(
        TypeDefinition type,
        string image,
        string outerNamespace,
        string? nestedPrefix,
        bool indexStrings,
        SqliteCommand insertType, SqliteParameter pImg, SqliteParameter pNs, SqliteParameter pName,
        SqliteParameter pKind, SqliteParameter pDecl,
        SqliteCommand insertField, SqliteParameter pfTid, SqliteParameter pfName, SqliteParameter pfStatic,
        SqliteParameter pfConst, SqliteParameter pfDecl,
        SqliteCommand insertMethod, SqliteParameter pmTid, SqliteParameter pmTok, SqliteParameter pmName,
        SqliteParameter pmDecl,
        SqliteCommand insertString, SqliteParameter psLabel, SqliteParameter psVal,
        ref int typesIndexed, ref int fieldsIndexed, ref int methodsIndexed, ref int stringsIndexed)
    {
        var rawName = type.Name?.Value ?? "";
        if (string.IsNullOrEmpty(rawName))
            return;

        var displayName = FormatTypeName(rawName, type.GenericParameters);
        var fullLocalName = nestedPrefix is null ? displayName : $"{nestedPrefix}.{displayName}";
        var kind = ClassifyTypeKind(type);
        var decl = FormatTypeDeclaration(type, fullLocalName, kind);

        pImg.Value = image;
        pNs.Value = outerNamespace;
        pName.Value = fullLocalName;
        pKind.Value = kind;
        pDecl.Value = decl;
        var typeId = (long)insertType.ExecuteScalar()!;
        typesIndexed++;

        foreach (var field in type.Fields)
        {
            var fname = field.Name?.Value ?? "";
            if (string.IsNullOrEmpty(fname))
                continue;
            if (type.IsEnum && string.Equals(fname, "value__", StringComparison.Ordinal))
                continue;

            pfTid.Value = typeId;
            pfName.Value = fname;
            pfStatic.Value = field.IsStatic ? 1 : 0;
            pfConst.Value = field.IsLiteral ? 1 : 0;
            pfDecl.Value = FormatFieldDeclaration(field, type.IsEnum);
            insertField.ExecuteNonQuery();
            fieldsIndexed++;
        }

        var fullQualified = string.IsNullOrEmpty(outerNamespace) ? fullLocalName : $"{outerNamespace}.{fullLocalName}";
        foreach (var method in type.Methods)
        {
            if (MonoCilFactExtractor.IsPrivateScope(method))
                continue;

            var mName = method.Name?.Value ?? "";
            if (string.IsNullOrEmpty(mName))
                continue;

            pmTid.Value = typeId;
            pmTok.Value = $"0x{method.MetadataToken.ToUInt32():X8}";
            pmName.Value = mName;
            pmDecl.Value = FormatMethodDeclaration(method);
            insertMethod.ExecuteNonQuery();
            methodsIndexed++;

            if (indexStrings && method.CilMethodBody is { } body)
            {
                var seenStrings = new HashSet<string>(StringComparer.Ordinal);
                foreach (var ins in body.Instructions)
                {
                    if (ins.OpCode.Code == CilCode.Ldstr && ins.Operand is string { Length: > 0, } s && seenStrings.Add(s))
                    {
                        psLabel.Value = $"{fullQualified}.{mName}";
                        psVal.Value = s;
                        insertString.ExecuteNonQuery();
                        stringsIndexed++;
                    }
                }
            }
        }

        foreach (var nested in type.NestedTypes)
        {
            IndexTypeRecursive(
                nested,
                image,
                outerNamespace,
                fullLocalName,
                indexStrings,
                insertType, pImg, pNs, pName, pKind, pDecl,
                insertField, pfTid, pfName, pfStatic, pfConst, pfDecl,
                insertMethod, pmTid, pmTok, pmName, pmDecl,
                insertString, psLabel, psVal,
                ref typesIndexed, ref fieldsIndexed, ref methodsIndexed, ref stringsIndexed);
        }
    }

    private static string ClassifyTypeKind(TypeDefinition type)
    {
        if (type.IsEnum) return "enum";
        if (type.IsInterface) return "interface";
        if (type.IsDelegate) return "delegate";
        if (type.IsValueType) return "struct";
        return "class";
    }

    private static string FormatTypeName(string rawName, IList<GenericParameter> genericParams)
    {
        var tick = rawName.IndexOf('`');
        var baseName = tick >= 0 ? rawName[..tick] : rawName;
        if (genericParams.Count == 0 || tick < 0)
            return baseName;
        var arityStr = rawName[(tick + 1)..];
        if (!int.TryParse(arityStr, out var arity) || arity <= 0 || arity > genericParams.Count)
            return baseName;
        var ownParams = genericParams.Skip(genericParams.Count - arity).Select(gp => gp.Name?.Value ?? "T");
        return $"{baseName}<{string.Join(", ", ownParams)}>";
    }

    private static string FormatTypeDeclaration(TypeDefinition type, string name, string kind)
    {
        var sb = new StringBuilder();
        sb.Append(FormatTypeVisibility(type));
        if (kind == "class")
        {
            if (type.IsAbstract && type.IsSealed) sb.Append(" static");
            else if (type.IsAbstract) sb.Append(" abstract");
            else if (type.IsSealed) sb.Append(" sealed");
        }

        sb.Append(' ').Append(kind).Append(' ').Append(name);

        var bases = new List<string>();
        if (type.BaseType is not null && kind == "class" &&
            !string.Equals(type.BaseType.FullName, "System.Object", StringComparison.Ordinal))
        {
            bases.Add(FormatShortType(type.BaseType.FullName));
        }

        foreach (var iface in type.Interfaces)
        {
            if (iface.Interface is not null)
                bases.Add(FormatShortType(iface.Interface.FullName));
        }

        if (bases.Count > 0)
            sb.Append(" : ").Append(string.Join(", ", bases));
        return sb.ToString();
    }

    private static string FormatTypeVisibility(TypeDefinition type) =>
        (type.Attributes & TypeAttributes.VisibilityMask) switch
        {
            TypeAttributes.Public or TypeAttributes.NestedPublic => "public",
            TypeAttributes.NestedPrivate => "private",
            TypeAttributes.NestedFamily => "protected",
            TypeAttributes.NestedFamilyOrAssembly => "protected internal",
            _ => "internal",
        };

    private static string FormatFieldDeclaration(FieldDefinition field, bool isEnum)
    {
        var name = field.Name?.Value ?? "";
        if (isEnum && field.IsLiteral && field.Constant is not null)
        {
            var val = DecodeConstant(field.Constant);
            return $"{name} = {val}";
        }

        var vis = (field.Attributes & FieldAttributes.FieldAccessMask) switch
        {
            FieldAttributes.Public => "public",
            FieldAttributes.Private => "private",
            FieldAttributes.Family => "protected",
            FieldAttributes.FamilyOrAssembly => "protected internal",
            _ => "internal",
        };
        var mods = new List<string> { vis };
        if (field.IsLiteral) mods.Add("const");
        else
        {
            if (field.IsStatic) mods.Add("static");
            if (field.IsInitOnly) mods.Add("readonly");
        }

        var typeStr = FormatTypeSignature(field.Signature?.FieldType);
        var suffix = field.IsLiteral && field.Constant is not null ? $" = {DecodeConstant(field.Constant)}" : "";
        return $"{string.Join(' ', mods)} {typeStr} {name}{suffix};";
    }

    internal static string FormatMethodDeclaration(MethodDefinition method)
    {
        var vis = (method.Attributes & MethodAttributes.MemberAccessMask) switch
        {
            MethodAttributes.Public => "public",
            MethodAttributes.Private => "private",
            MethodAttributes.Family => "protected",
            MethodAttributes.FamilyOrAssembly => "protected internal",
            MethodAttributes.CompilerControlled => "privatescope",
            _ => "internal",
        };
        var mods = new List<string> { vis };
        if (method.IsStatic) mods.Add("static");
        else if (method.IsAbstract) mods.Add("abstract");
        else if (method.IsVirtual && !method.IsFinal) mods.Add("virtual");

        var ret = FormatTypeSignature(method.Signature?.ReturnType);
        var name = method.Name?.Value ?? "";
        if (method.GenericParameters.Count > 0)
            name += $"<{string.Join(", ", method.GenericParameters.Select(gp => gp.Name?.Value ?? "T"))}>";

        var parms = method.Parameters.Select(p =>
        {
            var isOutOnly = p.Definition is { IsOut: true, IsIn: false, };
            var pType = isOutOnly && p.ParameterType is ByReferenceTypeSignature byRef
                ? $"out {FormatTypeSignature(byRef.BaseType)}"
                : FormatTypeSignature(p.ParameterType);
            var pName = string.IsNullOrEmpty(p.Name) ? $"arg{p.MethodSignatureIndex}" : p.Name;
            return $"{pType} {pName}";
        });
        return $"{string.Join(' ', mods)} {ret} {name}({string.Join(", ", parms)})";
    }

    internal static string FormatTypeSignature(TypeSignature? sig)
    {
        if (sig is null) return "void";
        return sig switch
        {
            CorLibTypeSignature cor => cor.ElementType switch
            {
                ElementType.Void => "void",
                ElementType.Boolean => "bool",
                ElementType.Char => "char",
                ElementType.I1 => "sbyte",
                ElementType.U1 => "byte",
                ElementType.I2 => "short",
                ElementType.U2 => "ushort",
                ElementType.I4 => "int",
                ElementType.U4 => "uint",
                ElementType.I8 => "long",
                ElementType.U8 => "ulong",
                ElementType.R4 => "float",
                ElementType.R8 => "double",
                ElementType.String => "string",
                ElementType.Object => "object",
                ElementType.I => "nint",
                ElementType.U => "nuint",
                _ => cor.Name ?? "object",
            },
            SzArrayTypeSignature arr => $"{FormatTypeSignature(arr.BaseType)}[]",
            ArrayTypeSignature arr => $"{FormatTypeSignature(arr.BaseType)}[{new string(',', Math.Max(0, arr.Rank - 1))}]",
            ByReferenceTypeSignature byRef => $"ref {FormatTypeSignature(byRef.BaseType)}",
            PointerTypeSignature ptr => $"{FormatTypeSignature(ptr.BaseType)}*",
            GenericInstanceTypeSignature git =>
                $"{FormatShortType(StripArity(git.GenericType.FullName))}<{string.Join(", ", git.TypeArguments.Select(FormatTypeSignature))}>",
            GenericParameterSignature gp => gp.Name ?? (gp.ParameterType == GenericParameterType.Method ? $"!!{gp.Index}" : $"!{gp.Index}"),
            TypeDefOrRefSignature tdor => FormatShortType(StripArity(tdor.FullName)),
            _ => FormatShortType(sig.FullName),
        };
    }

    private static string FormatShortType(string fullName) =>
        fullName.Replace('/', '.').Replace('+', '.');

    private static string StripArity(string name)
    {
        var tick = name.IndexOf('`');
        return tick >= 0 ? name[..tick] : name;
    }

    private static string DecodeConstant(Constant constant)
    {
        if (constant.Value is null)
            return "null";
        var bytes = constant.Value.Data;
        return constant.Type switch
        {
            ElementType.Boolean => bytes.Length >= 1 && bytes[0] != 0 ? "true" : "false",
            ElementType.Char => bytes.Length >= 2 ? FormatCharConstant(BitConverter.ToChar(bytes, 0)) : "'\\0'",
            ElementType.I1 => bytes.Length >= 1 ? ((sbyte)bytes[0]).ToString() : "0",
            ElementType.U1 => bytes.Length >= 1 ? bytes[0].ToString() : "0",
            ElementType.I2 => bytes.Length >= 2 ? BitConverter.ToInt16(bytes, 0).ToString() : "0",
            ElementType.U2 => bytes.Length >= 2 ? BitConverter.ToUInt16(bytes, 0).ToString() : "0",
            ElementType.I4 => bytes.Length >= 4 ? BitConverter.ToInt32(bytes, 0).ToString() : "0",
            ElementType.U4 => bytes.Length >= 4 ? BitConverter.ToUInt32(bytes, 0).ToString() : "0",
            ElementType.I8 => bytes.Length >= 8 ? BitConverter.ToInt64(bytes, 0).ToString() : "0",
            ElementType.U8 => bytes.Length >= 8 ? BitConverter.ToUInt64(bytes, 0).ToString() : "0",
            ElementType.R4 => bytes.Length >= 4 ? BitConverter.ToSingle(bytes, 0).ToString("G9") : "0",
            ElementType.R8 => bytes.Length >= 8 ? BitConverter.ToDouble(bytes, 0).ToString("G17") : "0",
            ElementType.String => $"\"{Encoding.Unicode.GetString(bytes)}\"",
            _ => "0",
        };
    }

    private static string FormatCharConstant(char ch) => ch switch
    {
        '\0' => "'\\0'",
        '\'' => "'\\''",
        '\\' => "'\\\\'",
        '\n' => "'\\n'",
        '\r' => "'\\r'",
        '\t' => "'\\t'",
        _ when char.IsControl(ch) => $"'\\u{(int)ch:x4}'",
        _ => $"'{ch}'",
    };

    private static void ExecuteNonQuery(SqliteConnection conn, string sql)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        cmd.ExecuteNonQuery();
    }
}
