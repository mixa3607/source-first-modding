namespace Sfm.Tools.Services.Unity.Index;

internal static class UnityAssetSchema
{
    public const string CreateTablesSql = """
        CREATE TABLE meta (
            key TEXT PRIMARY KEY,
            value TEXT NOT NULL
        );

        CREATE TABLE assets (
            id INTEGER PRIMARY KEY AUTOINCREMENT,
            guid TEXT UNIQUE,
            asset_path TEXT UNIQUE NOT NULL,
            name TEXT NOT NULL,
            kind TEXT NOT NULL,
            byte_size INTEGER NOT NULL
        );

        CREATE TABLE scripts (
            id INTEGER PRIMARY KEY AUTOINCREMENT,
            guid TEXT NOT NULL,
            file_id INTEGER NOT NULL,
            assembly TEXT NOT NULL,
            namespace TEXT NOT NULL,
            class_name TEXT NOT NULL,
            full_name TEXT NOT NULL,
            script_path TEXT,
            UNIQUE(guid, file_id)
        );

        CREATE TABLE layers (
            layer_index INTEGER PRIMARY KEY,
            name TEXT NOT NULL
        );

        CREATE TABLE containers (
            id INTEGER PRIMARY KEY AUTOINCREMENT,
            asset_id INTEGER NOT NULL REFERENCES assets(id),
            asset_path TEXT UNIQUE NOT NULL,
            kind TEXT NOT NULL,
            gameobject_count INTEGER NOT NULL,
            component_count INTEGER NOT NULL
        );

        CREATE TABLE gameobjects (
            id INTEGER PRIMARY KEY AUTOINCREMENT,
            container_id INTEGER NOT NULL REFERENCES containers(id),
            file_id INTEGER NOT NULL,
            name TEXT NOT NULL,
            parent_file_id INTEGER,
            hierarchy_path TEXT NOT NULL,
            layer INTEGER,
            layer_name TEXT,
            tag TEXT,
            is_active INTEGER,
            line_start INTEGER NOT NULL,
            UNIQUE(container_id, file_id)
        );

        CREATE TABLE components (
            id INTEGER PRIMARY KEY AUTOINCREMENT,
            container_id INTEGER NOT NULL REFERENCES containers(id),
            file_id INTEGER NOT NULL,
            go_id INTEGER REFERENCES gameobjects(id),
            class_id INTEGER NOT NULL,
            unity_type TEXT NOT NULL,
            script_guid TEXT,
            script_file_id INTEGER,
            script_name TEXT,
            name TEXT,
            enabled INTEGER,
            line_start INTEGER NOT NULL,
            line_end INTEGER NOT NULL,
            yaml_body TEXT
        );

        CREATE TABLE asset_refs (
            id INTEGER PRIMARY KEY AUTOINCREMENT,
            container_id INTEGER NOT NULL REFERENCES containers(id),
            component_id INTEGER NOT NULL REFERENCES components(id),
            field_name TEXT NOT NULL,
            target_guid TEXT NOT NULL,
            target_file_id INTEGER NOT NULL,
            target_asset_id INTEGER REFERENCES assets(id),
            target_path TEXT,
            target_script_name TEXT
        );

        CREATE TABLE resources (
            id INTEGER PRIMARY KEY AUTOINCREMENT,
            resource_path TEXT NOT NULL,
            collection TEXT NOT NULL,
            path_id INTEGER NOT NULL,
            asset_path TEXT
        );

        CREATE TABLE shaders (
            id INTEGER PRIMARY KEY AUTOINCREMENT,
            name TEXT NOT NULL,
            json_path TEXT NOT NULL,
            fallback_name TEXT NOT NULL,
            subshader_count INTEGER NOT NULL,
            keywords_json TEXT NOT NULL,
            properties_json TEXT NOT NULL,
            dependencies_json TEXT NOT NULL
        );

        CREATE TABLE compute_shaders (
            id INTEGER PRIMARY KEY AUTOINCREMENT,
            name TEXT NOT NULL,
            guid TEXT,
            asset_path TEXT UNIQUE NOT NULL,
            kernels_json TEXT NOT NULL,
            kernel_count INTEGER NOT NULL,
            variant_count INTEGER NOT NULL
        );

        CREATE TABLE settings (
            id INTEGER PRIMARY KEY AUTOINCREMENT,
            category TEXT NOT NULL,
            name TEXT NOT NULL,
            json_path TEXT NOT NULL,
            json_body TEXT NOT NULL
        );
        """;

    public const string PostIndexSql = """
        CREATE INDEX idx_assets_kind ON assets(kind);
        CREATE INDEX idx_assets_name ON assets(name);
        CREATE INDEX idx_scripts_fullname ON scripts(full_name);
        CREATE INDEX idx_containers_kind ON containers(kind);
        CREATE INDEX idx_gameobjects_container ON gameobjects(container_id);
        CREATE INDEX idx_gameobjects_name ON gameobjects(name);
        CREATE INDEX idx_components_container ON components(container_id);
        CREATE INDEX idx_components_go ON components(go_id);
        CREATE INDEX idx_components_type ON components(unity_type);
        CREATE INDEX idx_components_script ON components(script_name);
        CREATE INDEX idx_refs_component ON asset_refs(component_id);
        CREATE INDEX idx_refs_target_asset ON asset_refs(target_asset_id);
        CREATE INDEX idx_refs_target_path ON asset_refs(target_path);
        CREATE INDEX idx_refs_target_guid ON asset_refs(target_guid);
        CREATE INDEX idx_resources_path ON resources(resource_path);
        CREATE INDEX idx_shaders_name ON shaders(name);
        CREATE INDEX idx_compute_shaders_name ON compute_shaders(name);
        CREATE INDEX idx_settings_cat ON settings(category);

        CREATE VIEW v_gameobjects AS
        SELECT
            c.asset_path AS container_path,
            c.kind AS container_kind,
            g.id AS go_id,
            g.file_id,
            g.name,
            g.hierarchy_path,
            g.layer,
            g.layer_name,
            g.tag,
            g.is_active,
            g.line_start
        FROM gameobjects g
        JOIN containers c ON c.id = g.container_id;

        CREATE VIEW v_components AS
        SELECT
            comp.id AS component_id,
            c.asset_path AS container_path,
            c.kind AS container_kind,
            g.hierarchy_path,
            g.name AS go_name,
            g.layer,
            g.layer_name,
            comp.file_id,
            comp.class_id,
            comp.unity_type,
            comp.script_name,
            comp.name,
            comp.enabled,
            comp.line_start,
            comp.line_end,
            comp.yaml_body
        FROM components comp
        JOIN containers c ON c.id = comp.container_id
        LEFT JOIN gameobjects g ON g.id = comp.go_id;

        CREATE VIEW v_monobehaviours AS
        SELECT * FROM v_components WHERE unity_type = 'MonoBehaviour';

        CREATE VIEW v_refs AS
        SELECT
            c.asset_path AS src_container,
            g.hierarchy_path AS src_hierarchy_path,
            comp.unity_type AS src_unity_type,
            comp.script_name AS src_script_name,
            r.field_name,
            r.target_guid,
            r.target_file_id,
            r.target_path,
            a.kind AS target_kind,
            r.target_script_name
        FROM asset_refs r
        JOIN containers c ON c.id = r.container_id
        JOIN components comp ON comp.id = r.component_id
        LEFT JOIN gameobjects g ON g.id = comp.go_id
        LEFT JOIN assets a ON a.id = r.target_asset_id;

        CREATE VIRTUAL TABLE fts_assets USING fts5(asset_path, name, kind, content='assets', content_rowid='id');
        INSERT INTO fts_assets(fts_assets) VALUES ('rebuild');

        CREATE VIRTUAL TABLE fts_gameobjects USING fts5(name, hierarchy_path, content='gameobjects', content_rowid='id');
        INSERT INTO fts_gameobjects(fts_gameobjects) VALUES ('rebuild');

        CREATE VIRTUAL TABLE fts_components USING fts5(unity_type, script_name, name, yaml_body, content='components', content_rowid='id');
        INSERT INTO fts_components(fts_components) VALUES ('rebuild');

        CREATE VIRTUAL TABLE fts_shaders USING fts5(name, properties_json, keywords_json, content='shaders', content_rowid='id');
        INSERT INTO fts_shaders(fts_shaders) VALUES ('rebuild');

        CREATE VIRTUAL TABLE fts_compute_shaders USING fts5(name, kernels_json, content='compute_shaders', content_rowid='id');
        INSERT INTO fts_compute_shaders(fts_compute_shaders) VALUES ('rebuild');
        """;
}
