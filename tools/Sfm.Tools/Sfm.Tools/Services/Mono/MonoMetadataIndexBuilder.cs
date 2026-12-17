using AsmResolver.DotNet;
using AsmResolver.PE.DotNet.Cil;
using JetBrains.Annotations;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;
using Sfm.Tools.Services.Roslyn;

namespace Sfm.Tools.Services.Mono;

[UsedImplicitly(ImplicitUseTargetFlags.WithMembers)]
public sealed record MonoIndexBuildSummary(
    string OutputPath,
    int AssembliesIndexed,
    int TypesIndexed,
    int FieldsIndexed,
    int MethodsIndexed,
    int StringsIndexed);

public interface IMonoMetadataIndexBuilder
{
    MonoIndexBuildSummary Build(string managedDir, string targetAssembly, string outputPath);
}

public sealed class MonoMetadataIndexBuilder(
    IReferenceModuleLoader moduleLoader,
    ILogger<MonoMetadataIndexBuilder> logger) : IMonoMetadataIndexBuilder
{
    private readonly IReferenceModuleLoader _moduleLoader = moduleLoader;
    private readonly ILogger<MonoMetadataIndexBuilder> _logger = logger;

    public MonoIndexBuildSummary Build(string managedDir, string targetAssembly, string outputPath)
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
                        module = _moduleLoader.Load(dllPath);
                    }
                    catch (Exception ex)
                    {
                        _logger.LogDebug("Skipping non-managed DLL '{Image}': {Error}", image, ex.Message);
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

        _logger.LogDebug(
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

        var displayName = MonoDeclarationFormatter.FormatTypeName(rawName, type.GenericParameters);
        var fullLocalName = nestedPrefix is null ? displayName : $"{nestedPrefix}.{displayName}";
        var kind = MonoDeclarationFormatter.ClassifyTypeKind(type);
        var decl = MonoDeclarationFormatter.FormatTypeDeclaration(type, fullLocalName, kind);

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
            pfDecl.Value = MonoDeclarationFormatter.FormatFieldDeclaration(field, type.IsEnum);
            insertField.ExecuteNonQuery();
            fieldsIndexed++;
        }

        var fullQualified = string.IsNullOrEmpty(outerNamespace) ? fullLocalName : $"{outerNamespace}.{fullLocalName}";
        foreach (var method in type.Methods)
        {
            if (MonoProxyResolver.IsPrivateScope(method))
                continue;

            var mName = method.Name?.Value ?? "";
            if (string.IsNullOrEmpty(mName))
                continue;

            pmTid.Value = typeId;
            pmTok.Value = $"0x{method.MetadataToken.ToUInt32():X8}";
            pmName.Value = mName;
            pmDecl.Value = MonoDeclarationFormatter.FormatMethodDeclaration(method);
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

    private static void ExecuteNonQuery(SqliteConnection conn, string sql)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        cmd.ExecuteNonQuery();
    }
}
