using JetBrains.Annotations;

namespace Sfm.Common.Services.Il2Cpp;

[UsedImplicitly(ImplicitUseTargetFlags.WithMembers)]
public static class Il2CppSchema
{
    public const long DefaultImageBase = 0x180000000L;

    public const string CreateTablesSql = """
        CREATE TABLE meta (
            key TEXT PRIMARY KEY,
            value TEXT NOT NULL
        );

        CREATE TABLE types (
            id INTEGER PRIMARY KEY,
            image TEXT NOT NULL,
            namespace TEXT NOT NULL,
            name TEXT NOT NULL,
            kind TEXT NOT NULL,
            enclosing_type_id INTEGER,
            enum_underlying_nbytes INTEGER,
            declaration TEXT NOT NULL
        );

        CREATE TABLE fields (
            id INTEGER PRIMARY KEY AUTOINCREMENT,
            type_id INTEGER NOT NULL,
            name TEXT NOT NULL,
            type_name TEXT NOT NULL,
            offset INTEGER,
            offset_hex TEXT,
            is_static INTEGER NOT NULL,
            is_const INTEGER NOT NULL,
            is_private INTEGER NOT NULL,
            is_internal INTEGER NOT NULL,
            const_value INTEGER,
            declaration TEXT NOT NULL
        );

        CREATE TABLE methods (
            id INTEGER PRIMARY KEY AUTOINCREMENT,
            type_id INTEGER NOT NULL,
            name TEXT NOT NULL,
            is_static INTEGER NOT NULL,
            is_private INTEGER NOT NULL,
            param_count INTEGER NOT NULL,
            rva INTEGER,
            rva_hex TEXT,
            file_offset INTEGER,
            va INTEGER,
            va_hex TEXT,
            slot INTEGER,
            declaration TEXT NOT NULL
        );

        CREATE TABLE script_methods (
            id INTEGER PRIMARY KEY AUTOINCREMENT,
            rva INTEGER NOT NULL,
            rva_hex TEXT NOT NULL,
            va INTEGER NOT NULL,
            va_hex TEXT NOT NULL,
            name TEXT NOT NULL,
            signature TEXT NOT NULL,
            type_signature TEXT NOT NULL
        );

        CREATE TABLE function_ranges (
            id INTEGER PRIMARY KEY AUTOINCREMENT,
            start_rva INTEGER NOT NULL,
            end_rva INTEGER NOT NULL,
            start_va INTEGER NOT NULL,
            end_va INTEGER NOT NULL,
            name TEXT
        );

        CREATE TABLE strings (
            id INTEGER PRIMARY KEY,
            rva INTEGER NOT NULL,
            rva_hex TEXT NOT NULL,
            va INTEGER NOT NULL,
            va_hex TEXT NOT NULL,
            value TEXT NOT NULL
        );

        CREATE TABLE script_metadata (
            id INTEGER PRIMARY KEY AUTOINCREMENT,
            rva INTEGER NOT NULL,
            rva_hex TEXT NOT NULL,
            va INTEGER NOT NULL,
            va_hex TEXT NOT NULL,
            name TEXT NOT NULL,
            signature TEXT
        );

        CREATE TABLE script_metadata_methods (
            id INTEGER PRIMARY KEY AUTOINCREMENT,
            rva INTEGER NOT NULL,
            rva_hex TEXT NOT NULL,
            va INTEGER NOT NULL,
            va_hex TEXT NOT NULL,
            name TEXT NOT NULL,
            method_rva INTEGER NOT NULL,
            method_va INTEGER NOT NULL
        );
        """;

    public const string CreateIndexesSql = """
        CREATE INDEX idx_types_ns_name ON types(namespace, name);
        CREATE INDEX idx_types_name ON types(name);
        CREATE INDEX idx_types_enclosing ON types(enclosing_type_id);
        CREATE INDEX idx_types_kind ON types(kind);
        CREATE INDEX idx_fields_type_id ON fields(type_id);
        CREATE INDEX idx_fields_name ON fields(name);
        CREATE INDEX idx_methods_type_id ON methods(type_id);
        CREATE INDEX idx_methods_type_name ON methods(type_id, name);
        CREATE INDEX idx_methods_rva ON methods(rva);
        CREATE INDEX idx_methods_va_hex ON methods(va_hex);
        CREATE INDEX idx_script_methods_rva ON script_methods(rva);
        CREATE INDEX idx_script_methods_va ON script_methods(va);
        CREATE INDEX idx_script_methods_name ON script_methods(name);
        CREATE INDEX idx_function_ranges_rva ON function_ranges(start_rva, end_rva);
        CREATE INDEX idx_function_ranges_va ON function_ranges(start_va, end_va);
        CREATE INDEX idx_strings_rva ON strings(rva);
        CREATE INDEX idx_script_metadata_rva ON script_metadata(rva);
        CREATE INDEX idx_script_metadata_name ON script_metadata(name);
        CREATE INDEX idx_script_metadata_methods_rva ON script_metadata_methods(rva);
        CREATE INDEX idx_script_metadata_methods_mrva ON script_metadata_methods(method_rva);

        CREATE VIRTUAL TABLE fts_types USING fts5(namespace, name, declaration, content='types', content_rowid='id');
        INSERT INTO fts_types(fts_types) VALUES ('rebuild');

        CREATE VIRTUAL TABLE fts_script_methods USING fts5(name, signature, content='script_methods', content_rowid='id');
        INSERT INTO fts_script_methods(fts_script_methods) VALUES ('rebuild');

        CREATE VIRTUAL TABLE fts_methods USING fts5(name, declaration, content='methods', content_rowid='id');
        INSERT INTO fts_methods(fts_methods) VALUES ('rebuild');

        CREATE VIRTUAL TABLE fts_strings USING fts5(value, content='strings', content_rowid='id');
        INSERT INTO fts_strings(fts_strings) VALUES ('rebuild');
        """;
}
