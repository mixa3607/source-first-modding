using System.Buffers;
using System.Globalization;
using System.Text.Encodings.Web;
using System.Text.Json;
using JetBrains.Annotations;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;
using Sfm.Common.Services;
using Sfm.Tools.Services.Unity.Yaml;
using YamlDotNet.Core;
using YamlDotNet.RepresentationModel;

namespace Sfm.Tools.Services.Unity.Index;

[UsedImplicitly(ImplicitUseTargetFlags.WithMembers)]
public sealed record UnityAssetIndexSummary(
    string OutputPath,
    int Assets,
    int Scripts,
    int Containers,
    int GameObjects,
    int Components,
    int AssetRefs,
    int Resources,
    int Shaders,
    int Settings);

public interface IUnityAssetIndexService
{
    UnityAssetIndexSummary Build(string dataDir, string? outputPath = null, string? il2CppDbPath = null);
}

public sealed class UnityAssetIndexService(ILogger<UnityAssetIndexService> logger) : IUnityAssetIndexService
{
    private static readonly SearchValues<string> GuidNeedle =
        SearchValues.Create(["guid:"], StringComparison.Ordinal);

    private static readonly YamlScalarNode KeyName = new("m_Name");
    private static readonly YamlScalarNode KeyLayer = new("m_Layer");
    private static readonly YamlScalarNode KeyTagString = new("m_TagString");
    private static readonly YamlScalarNode KeyIsActive = new("m_IsActive");
    private static readonly YamlScalarNode KeyGameObject = new("m_GameObject");
    private static readonly YamlScalarNode KeyFather = new("m_Father");
    private static readonly YamlScalarNode KeyEnabled = new("m_Enabled");
    private static readonly YamlScalarNode KeyScript = new("m_Script");

    private static readonly JsonSerializerOptions UnescapedJsonOptions = new()
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    private static readonly Dictionary<string, string> BuiltinGuids = new(StringComparer.Ordinal)
    {
        ["0000000000000000f000000000000000"] = "<unity-builtin-resources>",
        ["0000000000000000e000000000000000"] = "<unity-builtin-extra>",
        ["0000000000000000d000000000000000"] = "<unity-builtin-default>",
    };

    private static readonly HashSet<string> SkipAssetDirs = new(StringComparer.Ordinal)
    {
        "Mesh",
        "TerrainData",
        "OcclusionCullingData",
        "NavMeshData",
        "LightProbes",
        "AnimationClip",
        "Texture2D",
        "AudioClip",
        "Cubemap",
        "Font",
        "StreamingAssets",
        "Scripts",
        "Plugins",
    };

    private static readonly Dictionary<string, string> ContainerExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        [".unity"] = "scene",
        [".prefab"] = "prefab",
        [".mat"] = "material",
        [".rendertexture"] = "render_texture",
        [".controller"] = "controller",
        [".overridecontroller"] = "controller",
        [".lighting"] = "other_asset",
        [".mixer"] = "other_asset",
        [".terrainlayer"] = "other_asset",
        [".mask"] = "other_asset",
        [".flare"] = "other_asset",
        [".asset"] = "asset",
    };

    private static readonly string[] SettingsCategories =
    [
        "AudioManager",
        "AudioMixerController",
        "AudioMixerGroupController",
        "AudioMixerSnapshotController",
        "BuildSettings",
        "DelayedCallManager",
        "EditorBuildSettings",
        "EditorSettings",
        "GraphicsSettings",
        "InputManager",
        "NavMeshProjectSettings",
        "Physics2DSettings",
        "PhysicsManager",
        "PlayerSettings",
        "QualitySettings",
        "RuntimeInitializeOnLoadManager",
        "ShaderNameRegistry",
        "StreamingManager",
        "TagManager",
        "TimeManager",
        "VFXManager",
    ];

    private readonly ILogger<UnityAssetIndexService> _logger = logger;

    public UnityAssetIndexSummary Build(string dataDir, string? outputPath = null, string? il2CppDbPath = null)
    {
        var fullDataDir = Path.GetFullPath(dataDir);
        var upRoot = Path.Combine(fullDataDir, "unity-project", "ExportedProject");
        var pcAssets = Path.Combine(fullDataDir, "primary-content", "Assets");
        if (!Directory.Exists(upRoot))
            throw new DirectoryNotFoundException($"Missing unity-project ExportedProject at '{upRoot}'.");

        var fullOutput = Path.GetFullPath(string.IsNullOrWhiteSpace(outputPath)
            ? Path.Combine(fullDataDir, "unity-assets.sqlite")
            : outputPath);
        var resolvedIl2CppDb = string.IsNullOrWhiteSpace(il2CppDbPath) ? null : Path.GetFullPath(il2CppDbPath);

        var (assetRows, metaGuids, guidToPath) = CollectAssets(upRoot);
        var (scriptRows, scriptLookup) = UnityPluginTypeReader.CollectScripts(upRoot, metaGuids, resolvedIl2CppDb);
        var layerNames = LoadLayers(pcAssets);

        var containers = 0;
        var gameObjects = 0;
        var components = 0;
        var assetRefs = 0;
        var resources = 0;
        var shaders = 0;
        var settings = 0;

        SqliteIndexHelper.BuildAtomic(fullOutput, UnityAssetSchema.CreateTablesSql, (conn, tx) =>
        {
            var (assetIdByPath, assetIdByGuid) = InsertAssets(conn, tx, assetRows);
            InsertScripts(conn, tx, scriptRows);
            InsertLayers(conn, tx, layerNames);

            (containers, gameObjects, components, assetRefs) = IndexContainers(
                conn,
                tx,
                upRoot,
                assetRows,
                assetIdByPath,
                assetIdByGuid,
                guidToPath,
                scriptLookup,
                layerNames);
            resources = IndexResources(conn, tx, upRoot, pcAssets);
            shaders = IndexShaders(conn, tx, fullDataDir, pcAssets);
            settings = IndexSettings(conn, tx, fullDataDir, pcAssets);

            SqliteIndexHelper.ExecuteNonQuery(conn, UnityAssetSchema.PostIndexSql, tx);

            SqliteIndexHelper.InsertMeta(conn, tx, new (string Key, string Value)[]
            {
                ("count_assets", assetRows.Count.ToString(CultureInfo.InvariantCulture)),
                ("count_scripts", scriptRows.Count.ToString(CultureInfo.InvariantCulture)),
                ("count_containers", containers.ToString(CultureInfo.InvariantCulture)),
                ("count_gameobjects", gameObjects.ToString(CultureInfo.InvariantCulture)),
                ("count_components", components.ToString(CultureInfo.InvariantCulture)),
                ("count_asset_refs", assetRefs.ToString(CultureInfo.InvariantCulture)),
                ("count_resources", resources.ToString(CultureInfo.InvariantCulture)),
                ("count_shaders", shaders.ToString(CultureInfo.InvariantCulture)),
                ("count_settings", settings.ToString(CultureInfo.InvariantCulture)),
            });
        });

        var summary = new UnityAssetIndexSummary(
            fullOutput,
            assetRows.Count,
            scriptRows.Count,
            containers,
            gameObjects,
            components,
            assetRefs,
            resources,
            shaders,
            settings);

        _logger.LogInformation(
            "Built {OutputPath}: {Assets} assets, {Scripts} scripts, {Containers} containers, {GameObjects} gameobjects, {Components} components, {Refs} refs, {Shaders} shaders",
            summary.OutputPath, summary.Assets, summary.Scripts, summary.Containers,
            summary.GameObjects, summary.Components, summary.AssetRefs, summary.Shaders);

        return summary;
    }

    private static (List<AssetRow> Rows, Dictionary<string, string> MetaGuids, Dictionary<string, string> GuidToPath)
        CollectAssets(string upRoot)
    {
        var metaGuids = new Dictionary<string, string>(StringComparer.Ordinal);
        var rawRows = new List<(string Rel, string Name, string Kind, long ByteSize)>();

        foreach (var topName in new[] { "Assets", "ProjectSettings" })
        {
            var topDir = Path.Combine(upRoot, topName);
            if (!Directory.Exists(topDir))
                continue;

            foreach (var file in Directory.EnumerateFiles(topDir, "*", SearchOption.AllDirectories))
            {
                var rel = Path.GetRelativePath(upRoot, file).Replace('\\', '/');
                if (rel.EndsWith(".meta", StringComparison.OrdinalIgnoreCase))
                {
                    var guid = UnityMetaFileHelper.TryReadGuid(file);
                    if (guid is not null)
                        metaGuids[rel[..^5]] = guid;
                    continue;
                }

                var info = new FileInfo(file);
                rawRows.Add((rel, info.Name, ClassifyAsset(rel), info.Length));
            }
        }

        rawRows.Sort(static (a, b) => string.CompareOrdinal(a.Rel, b.Rel));

        var rows = new List<AssetRow>(rawRows.Count);
        var guidToPath = new Dictionary<string, string>(StringComparer.Ordinal);
        var seenGuids = new HashSet<string>(StringComparer.Ordinal);

        foreach (var (rel, name, kind, size) in rawRows)
        {
            string? guid = null;
            if (metaGuids.TryGetValue(rel, out var rawGuid) && seenGuids.Add(rawGuid))
            {
                guid = rawGuid;
                guidToPath[rawGuid] = rel;
            }

            rows.Add(new AssetRow(guid, rel, name, kind, size));
        }

        return (rows, metaGuids, guidToPath);
    }

    private static string ClassifyAsset(string relPath)
    {
        var parts = relPath.Split('/');
        var ext = Path.GetExtension(relPath).ToLowerInvariant();
        if (parts.Length > 0 && parts[0] == "ProjectSettings")
            return "settings";

        if (parts.Length >= 2 && parts[0] == "Assets")
        {
            var top = parts[1];
            return ext switch
            {
                ".unity" => "scene",
                ".prefab" => "prefab",
                ".cs" => "script",
                ".dll" when top == "Plugins" => "plugin_dll",
                ".mat" => "material",
                ".rendertexture" => "render_texture",
                ".shader" => "shader",
                ".controller" or ".overridecontroller" => "animator_controller",
                ".anim" => "animation",
                ".png" or ".texture2d" or ".jpg" or ".tga" or ".psd" => "texture",
                ".ogg" or ".wav" or ".mp3" => "audio",
                ".ttf" or ".otf" => "font",
                _ => top switch
                {
                    "ComputeShader" => "shader",
                    "Texture2D" or "Sprite" or "Cubemap" => "texture",
                    "AudioClip" => "audio",
                    "Font" => "font",
                    "MonoBehaviour" => "monobehaviour_asset",
                    "Mesh" => "mesh",
                    "TerrainData" or "TerrainLayer" => "terrain",
                    "Resources" => "resource",
                    _ => "other",
                },
            };
        }

        return "other";
    }

    private static string? GetIndexedContainerKind(string relPath)
    {
        var ext = Path.GetExtension(relPath);
        if (!ContainerExtensions.TryGetValue(ext, out var kind))
            return null;

        var parts = relPath.Split('/');
        if (parts.Length > 0 && parts[0] == "ProjectSettings")
            return "settings";

        if (parts.Length >= 2 && parts[0] == "Assets")
        {
            if (SkipAssetDirs.Contains(parts[1]))
                return null;

            if (kind == "asset")
            {
                return parts[1] switch
                {
                    "MonoBehaviour" => "monobehaviour_asset",
                    "Resources" => "resource_asset",
                    _ => "other_asset",
                };
            }

            return kind;
        }

        return null;
    }

    private static Dictionary<int, string> LoadLayers(string pcAssets)
    {
        var layers = new Dictionary<int, string>();
        var tagJson = Path.Combine(pcAssets, "TagManager", "TagManager.json");
        if (!File.Exists(tagJson))
            return layers;

        using var stream = File.OpenRead(tagJson);
        using var doc = JsonDocument.Parse(stream);
        if (doc.RootElement.TryGetProperty("m_Layers", out var arr) && arr.ValueKind == JsonValueKind.Array)
        {
            var idx = 0;
            foreach (var elem in arr.EnumerateArray())
            {
                if (elem.ValueKind == JsonValueKind.String)
                {
                    var name = elem.GetString();
                    if (!string.IsNullOrEmpty(name))
                        layers[idx] = name;
                }

                idx++;
            }
        }

        return layers;
    }

    private (int Containers, int GameObjects, int Components, int AssetRefs) IndexContainers(
        SqliteConnection conn,
        SqliteTransaction tx,
        string upRoot,
        List<AssetRow> assetRows,
        Dictionary<string, long> assetIdByPath,
        Dictionary<string, long> assetIdByGuid,
        Dictionary<string, string> guidToPath,
        Dictionary<(string Guid, long FileId), string> scriptLookup,
        Dictionary<int, string> layerNames)
    {
        using var insertContainer = conn.CreateCommand();
        insertContainer.Transaction = tx;
        insertContainer.CommandText = """
            INSERT INTO containers (asset_id, asset_path, kind, gameobject_count, component_count)
            VALUES ($aid, $path, $kind, $goCount, $compCount);
            SELECT last_insert_rowid();
            """;
        var pcAid = insertContainer.Parameters.Add("$aid", SqliteType.Integer);
        var pcPath = insertContainer.Parameters.Add("$path", SqliteType.Text);
        var pcKind = insertContainer.Parameters.Add("$kind", SqliteType.Text);
        var pcGoCount = insertContainer.Parameters.Add("$goCount", SqliteType.Integer);
        var pcCompCount = insertContainer.Parameters.Add("$compCount", SqliteType.Integer);
        insertContainer.Prepare();

        using var insertGo = conn.CreateCommand();
        insertGo.Transaction = tx;
        insertGo.CommandText = """
            INSERT INTO gameobjects (container_id, file_id, name, parent_file_id, hierarchy_path, layer, layer_name, tag, is_active, line_start)
            VALUES ($cid, $fid, $name, $pfid, $hpath, $layer, $lname, $tag, $active, $line);
            SELECT last_insert_rowid();
            """;
        var pgCid = insertGo.Parameters.Add("$cid", SqliteType.Integer);
        var pgFid = insertGo.Parameters.Add("$fid", SqliteType.Integer);
        var pgName = insertGo.Parameters.Add("$name", SqliteType.Text);
        var pgPfid = insertGo.Parameters.Add("$pfid", SqliteType.Integer);
        var pgHpath = insertGo.Parameters.Add("$hpath", SqliteType.Text);
        var pgLayer = insertGo.Parameters.Add("$layer", SqliteType.Integer);
        var pgLname = insertGo.Parameters.Add("$lname", SqliteType.Text);
        var pgTag = insertGo.Parameters.Add("$tag", SqliteType.Text);
        var pgActive = insertGo.Parameters.Add("$active", SqliteType.Integer);
        var pgLine = insertGo.Parameters.Add("$line", SqliteType.Integer);
        insertGo.Prepare();

        using var insertComp = conn.CreateCommand();
        insertComp.Transaction = tx;
        insertComp.CommandText = """
            INSERT INTO components (container_id, file_id, go_id, class_id, unity_type, script_guid, script_file_id, script_name, name, enabled, line_start, line_end, yaml_body)
            VALUES ($cid, $fid, $gid, $classId, $utype, $sguid, $sfid, $sname, $name, $enabled, $lstart, $lend, $body);
            SELECT last_insert_rowid();
            """;
        var pmCid = insertComp.Parameters.Add("$cid", SqliteType.Integer);
        var pmFid = insertComp.Parameters.Add("$fid", SqliteType.Integer);
        var pmGid = insertComp.Parameters.Add("$gid", SqliteType.Integer);
        var pmClassId = insertComp.Parameters.Add("$classId", SqliteType.Integer);
        var pmUtype = insertComp.Parameters.Add("$utype", SqliteType.Text);
        var pmSguid = insertComp.Parameters.Add("$sguid", SqliteType.Text);
        var pmSfid = insertComp.Parameters.Add("$sfid", SqliteType.Integer);
        var pmSname = insertComp.Parameters.Add("$sname", SqliteType.Text);
        var pmName = insertComp.Parameters.Add("$name", SqliteType.Text);
        var pmEnabled = insertComp.Parameters.Add("$enabled", SqliteType.Integer);
        var pmLstart = insertComp.Parameters.Add("$lstart", SqliteType.Integer);
        var pmLend = insertComp.Parameters.Add("$lend", SqliteType.Integer);
        var pmBody = insertComp.Parameters.Add("$body", SqliteType.Text);
        insertComp.Prepare();

        using var insertRef = conn.CreateCommand();
        insertRef.Transaction = tx;
        insertRef.CommandText = """
            INSERT INTO asset_refs (container_id, component_id, field_name, target_guid, target_file_id, target_asset_id, target_path, target_script_name)
            VALUES ($cid, $compId, $field, $tguid, $tfid, $taid, $tpath, $tsname);
            """;
        var prCid = insertRef.Parameters.Add("$cid", SqliteType.Integer);
        var prCompId = insertRef.Parameters.Add("$compId", SqliteType.Integer);
        var prField = insertRef.Parameters.Add("$field", SqliteType.Text);
        var prTguid = insertRef.Parameters.Add("$tguid", SqliteType.Text);
        var prTfid = insertRef.Parameters.Add("$tfid", SqliteType.Integer);
        var prTaid = insertRef.Parameters.Add("$taid", SqliteType.Integer);
        var prTpath = insertRef.Parameters.Add("$tpath", SqliteType.Text);
        var prTsname = insertRef.Parameters.Add("$tsname", SqliteType.Text);
        insertRef.Prepare();

        var containerCount = 0;
        var goTotal = 0;
        var compTotal = 0;
        var refTotal = 0;

        foreach (var asset in assetRows)
        {
            var containerKind = GetIndexedContainerKind(asset.AssetPath);
            if (containerKind is null)
                continue;

            var fullPath = Path.Combine(upRoot, asset.AssetPath);
            if (!UnityYamlFile.TryLoad(fullPath, out var yamlFile) || yamlFile is null)
                continue;

            var docs = yamlFile.Documents.Where(d => d.ClassId.HasValue && d.FileId.HasValue).ToList();
            if (docs.Count == 0)
                continue;

            var goRaw = new Dictionary<long, GameObjectRaw>();
            var trToGo = new Dictionary<long, long>();
            var trToFather = new Dictionary<long, long?>();
            var parsedMeta = new Dictionary<int, ComponentParsedMeta>(docs.Count);

            for (var i = 0; i < docs.Count; i++)
            {
                var doc = docs[i];
                var ut = doc.UnityType;
                var fid = doc.FileId!.Value;
                var isNoise = UnityAssetBodyCompactor.NoiseComponentTypes.Contains(ut);
                var hasGuid = doc.RawBodyMayContainAny(GuidNeedle);

                // For large non-hierarchy noise documents without external GUID references (e.g. 23 MiB LightProbes.asset),
                // skip full YamlDotNet DOM parsing and extract only header-level component metadata.
                if (isNoise && ut is not ("GameObject" or "Transform" or "RectTransform") && !hasGuid &&
                    (doc.RawBody?.Length ?? 0) > 65536)
                {
                    parsedMeta[i] = ExtractFastHeaderMeta(doc.RawBody, scriptLookup, guidToPath);
                    continue;
                }

                YamlMappingNode? root;
                try
                {
                    root = doc.ParseRootUncached();
                }
                catch (YamlException ex)
                {
                    _logger.LogWarning(
                        "Failed to parse Unity YAML document in {AssetPath}:{LineStart} ({UnityType}): {Message}",
                        asset.AssetPath, doc.LineStart, ut, ex.Message);
                    var fallback = ExtractFastHeaderMeta(doc.RawBody, scriptLookup, guidToPath);
                    if (ut == "GameObject")
                        goRaw[fid] = ExtractFastGameObject(doc.RawBody, doc.LineStart);
                    parsedMeta[i] = fallback;
                    continue;
                }

                var bodyMap = GetDocumentBodyMapping(root);

                if (ut == "GameObject")
                {
                    var name = GetScalarString(bodyMap, KeyName) ?? string.Empty;
                    var layer = GetScalarInt(bodyMap, KeyLayer);
                    var tag = GetScalarString(bodyMap, KeyTagString);
                    var active = GetScalarInt(bodyMap, KeyIsActive);
                    goRaw[fid] = new GameObjectRaw(name, layer, tag, active, doc.LineStart);
                    var refs = hasGuid ? ExtractExternalRefs(root, skipKeys: null) : [];
                    parsedMeta[i] = new ComponentParsedMeta(null, name, null, null, null, null, refs);
                }
                else if (ut is "Transform" or "RectTransform")
                {
                    var goFid = GetRefFileId(bodyMap, KeyGameObject);
                    var fatherFid = GetRefFileId(bodyMap, KeyFather);
                    if (goFid is { } gf)
                        trToGo[fid] = gf;
                    trToFather[fid] = fatherFid is { } ff && ff != 0 ? ff : null;

                    var name = GetNonEmptyScalarString(bodyMap, KeyName);
                    var enabled = GetScalarInt(bodyMap, KeyEnabled);
                    var refs = hasGuid ? ExtractExternalRefs(root, skipKeys: null) : [];
                    parsedMeta[i] = new ComponentParsedMeta(
                        goFid is { } g && g != 0 ? g : null,
                        name,
                        enabled,
                        null,
                        null,
                        null,
                        refs);
                }
                else
                {
                    var goFid = GetRefFileId(bodyMap, KeyGameObject);
                    var name = GetNonEmptyScalarString(bodyMap, KeyName);
                    var enabled = GetScalarInt(bodyMap, KeyEnabled);
                    string? scriptGuid = null;
                    long? scriptFid = null;
                    if (bodyMap is not null &&
                        bodyMap.Children.TryGetValue(KeyScript, out var scriptNode) &&
                        UnityObjectRef.TryRead(scriptNode, out var scriptRef) &&
                        UnityMetaFileHelper.IsValidGuid(scriptRef.Guid))
                    {
                        scriptGuid = scriptRef.Guid!.ToLowerInvariant();
                        scriptFid = scriptRef.FileId;
                    }

                    var scriptName = ResolveScriptName(scriptGuid, scriptFid, scriptLookup, guidToPath);
                    var skipKeys = UnityAssetBodyCompactor.IsEs3ReferenceManager(scriptName)
                        ? UnityAssetBodyCompactor.Es3TruncatedSubblocks
                        : null;
                    var refs = hasGuid ? ExtractExternalRefs(root, skipKeys) : [];

                    parsedMeta[i] = new ComponentParsedMeta(
                        goFid is { } g && g != 0 ? g : null,
                        name,
                        enabled,
                        scriptGuid,
                        scriptFid,
                        scriptName,
                        refs);
                }
            }

            var goParentGo = new Dictionary<long, long?>(trToGo.Count);
            foreach (var (trFid, goFid) in trToGo)
            {
                long? parentGo = null;
                if (trToFather.TryGetValue(trFid, out var fatherTr) && fatherTr is { } ft && trToGo.TryGetValue(ft, out var pg))
                    parentGo = pg;
                goParentGo[goFid] = parentGo;
            }

            var hierarchyCache = new Dictionary<long, string>(goRaw.Count);
            string GetHierarchy(long goFid)
            {
                if (hierarchyCache.TryGetValue(goFid, out var cached))
                    return cached;

                var visited = new HashSet<long>();
                var parts = new List<string>();
                long? cur = goFid;
                while (cur is { } id && goRaw.TryGetValue(id, out var raw) && visited.Add(id))
                {
                    parts.Add(string.IsNullOrEmpty(raw.Name) ? $"<{id}>" : raw.Name);
                    cur = goParentGo.GetValueOrDefault(id);
                }

                parts.Reverse();
                var pathStr = string.Join('/', parts);
                hierarchyCache[goFid] = pathStr;
                return pathStr;
            }

            pcAid.Value = assetIdByPath[asset.AssetPath];
            pcPath.Value = asset.AssetPath;
            pcKind.Value = containerKind;
            pcGoCount.Value = goRaw.Count;
            pcCompCount.Value = docs.Count;
            var containerId = (long)insertContainer.ExecuteScalar()!;
            containerCount++;

            var goIdByFid = new Dictionary<long, long>(goRaw.Count);
            foreach (var (goFid, go) in goRaw)
            {
                var layerName = go.Layer is { } layerIdx
                    ? layerNames.GetValueOrDefault(layerIdx, string.Empty)
                    : null;
                var parentFid = goParentGo.GetValueOrDefault(goFid);

                pgCid.Value = containerId;
                pgFid.Value = goFid;
                pgName.Value = go.Name;
                pgPfid.Value = parentFid is { } pf ? pf : DBNull.Value;
                pgHpath.Value = GetHierarchy(goFid);
                pgLayer.Value = go.Layer is { } l ? l : DBNull.Value;
                pgLname.Value = layerName is not null ? layerName : DBNull.Value;
                pgTag.Value = go.Tag is not null ? go.Tag : DBNull.Value;
                pgActive.Value = go.IsActive is { } act ? act : DBNull.Value;
                pgLine.Value = go.LineStart;

                var gid = (long)insertGo.ExecuteScalar()!;
                goIdByFid[goFid] = gid;
                goTotal++;
            }

            for (var i = 0; i < docs.Count; i++)
            {
                var doc = docs[i];
                var ut = doc.UnityType;
                var fid = doc.FileId!.Value;
                var meta = parsedMeta[i];

                long? goId;
                string? compName;
                int? enabled;
                string? sguid;
                long? sfid;
                string? sname;

                if (ut == "GameObject")
                {
                    goId = goIdByFid.TryGetValue(fid, out var gid) ? gid : null;
                    compName = goRaw.TryGetValue(fid, out var goInfo) ? goInfo.Name : meta.Name;
                    enabled = null;
                    sguid = null;
                    sfid = null;
                    sname = null;
                }
                else
                {
                    goId = meta.GoFileId is { } gf && goIdByFid.TryGetValue(gf, out var gid) ? gid : null;
                    compName = meta.Name;
                    enabled = meta.Enabled;
                    sguid = meta.ScriptGuid;
                    sfid = meta.ScriptFileId;
                    sname = meta.ScriptName;
                }

                var yamlBody = UnityAssetBodyCompactor.Compact(doc.RawBody, doc.LineStart, ut, sname);

                pmCid.Value = containerId;
                pmFid.Value = fid;
                pmGid.Value = goId is { } g ? g : DBNull.Value;
                pmClassId.Value = doc.ClassId!.Value;
                pmUtype.Value = ut;
                pmSguid.Value = sguid is not null ? sguid : DBNull.Value;
                pmSfid.Value = sfid is { } sf ? sf : DBNull.Value;
                pmSname.Value = sname is not null ? sname : DBNull.Value;
                pmName.Value = compName is not null ? compName : DBNull.Value;
                pmEnabled.Value = enabled is { } en ? en : DBNull.Value;
                pmLstart.Value = doc.LineStart;
                pmLend.Value = doc.LineEnd;
                pmBody.Value = yamlBody is not null ? yamlBody : DBNull.Value;

                var compId = (long)insertComp.ExecuteScalar()!;
                compTotal++;

                foreach (var (fieldPath, tguid, tfid) in meta.Refs)
                {
                    prCid.Value = containerId;
                    prCompId.Value = compId;
                    prField.Value = fieldPath;
                    prTguid.Value = tguid;
                    prTfid.Value = tfid;
                    prTaid.Value = assetIdByGuid.TryGetValue(tguid, out var taid) ? taid : DBNull.Value;
                    var tpath = guidToPath.GetValueOrDefault(tguid) ?? BuiltinGuids.GetValueOrDefault(tguid);
                    prTpath.Value = tpath is not null ? tpath : DBNull.Value;
                    var tsname = scriptLookup.GetValueOrDefault((tguid, tfid));
                    prTsname.Value = tsname is not null ? tsname : DBNull.Value;
                    insertRef.ExecuteNonQuery();
                    refTotal++;
                }
            }
        }

        return (containerCount, goTotal, compTotal, refTotal);
    }

    private static string? ResolveScriptName(
        string? scriptGuid,
        long? scriptFid,
        Dictionary<(string Guid, long FileId), string> scriptLookup,
        Dictionary<string, string> guidToPath)
    {
        if (scriptGuid is null)
            return null;

        if (scriptFid is { } fid && scriptLookup.TryGetValue((scriptGuid, fid), out var found))
            return found;

        return guidToPath.GetValueOrDefault(scriptGuid);
    }

    private static List<(string FieldPath, string Guid, long FileId)> ExtractExternalRefs(
        YamlNode root,
        IReadOnlySet<string>? skipKeys)
    {
        var refs = new List<(string FieldPath, string Guid, long FileId)>();
        foreach (var match in UnityObjectRef.FindAllWithPaths(root, skipKeys))
        {
            if (UnityMetaFileHelper.IsValidGuid(match.Reference.Guid))
                refs.Add((match.FieldPath, match.Reference.Guid!.ToLowerInvariant(), match.Reference.FileId));
        }

        return refs;
    }

    private static GameObjectRaw ExtractFastGameObject(string? rawBody, int lineStart)
    {
        var name = string.Empty;
        int? layer = null;
        string? tag = null;
        int? isActive = null;

        if (!string.IsNullOrEmpty(rawBody))
        {
            using var reader = new StringReader(rawBody);
            for (var lineIdx = 0; lineIdx < 32 && reader.ReadLine() is { } line; lineIdx++)
            {
                if (!HasRootFieldIndent(line))
                    continue;

                var trimmed = line.AsSpan(2);
                if (trimmed.StartsWith("m_Name:", StringComparison.Ordinal))
                    name = UnquoteScalar(trimmed[7..].ToString());
                else if (trimmed.StartsWith("m_Layer:", StringComparison.Ordinal) &&
                         int.TryParse(trimmed[8..].Trim(), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var parsedLayer))
                    layer = parsedLayer;
                else if (trimmed.StartsWith("m_TagString:", StringComparison.Ordinal))
                    tag = UnquoteScalar(trimmed[12..].ToString());
                else if (trimmed.StartsWith("m_IsActive:", StringComparison.Ordinal) &&
                         int.TryParse(trimmed[11..].Trim(), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var parsedActive))
                    isActive = parsedActive;
            }
        }

        return new GameObjectRaw(name, layer, tag, isActive, lineStart);
    }

    private static ComponentParsedMeta ExtractFastHeaderMeta(
        string? rawBody,
        Dictionary<(string Guid, long FileId), string> scriptLookup,
        Dictionary<string, string> guidToPath)
    {
        if (string.IsNullOrEmpty(rawBody))
            return new ComponentParsedMeta(null, null, null, null, null, null, []);

        long? goFid = null;
        string? name = null;
        int? enabled = null;
        string? scriptGuid = null;
        long? scriptFid = null;

        using var reader = new StringReader(rawBody);
        for (var lineIdx = 0; lineIdx < 32 && reader.ReadLine() is { } line; lineIdx++)
        {
            if (!HasRootFieldIndent(line))
                continue;

            var trimmed = line[2..];
            if (goFid is null && trimmed.StartsWith("m_GameObject:", StringComparison.Ordinal))
            {
                var parsed = TryParseInlineFileId(trimmed);
                if (parsed is { } v && v != 0)
                    goFid = v;
            }
            else if (name is null && trimmed.StartsWith("m_Name:", StringComparison.Ordinal))
            {
                var val = UnquoteScalar(trimmed[7..]);
                if (val.Length > 0)
                    name = val;
            }
            else if (enabled is null && trimmed.StartsWith("m_Enabled:", StringComparison.Ordinal))
            {
                if (int.TryParse(trimmed[10..].Trim(), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var en))
                    enabled = en;
            }
            else if (scriptGuid is null && trimmed.StartsWith("m_Script:", StringComparison.Ordinal))
            {
                var parsedFid = TryParseInlineFileId(trimmed);
                var parsedGuid = TryParseInlineGuid(trimmed);
                if (parsedFid is { } sf && parsedGuid is not null)
                {
                    scriptFid = sf;
                    scriptGuid = parsedGuid;
                }
            }
        }

        var scriptName = ResolveScriptName(scriptGuid, scriptFid, scriptLookup, guidToPath);
        return new ComponentParsedMeta(goFid, name, enabled, scriptGuid, scriptFid, scriptName, []);
    }

    private static bool HasRootFieldIndent(string line) =>
        line.Length > 2 && line[0] == ' ' && line[1] == ' ' && line[2] != ' ';

    private static string? TryParseInlineGuid(string line)
    {
        var marker = line.IndexOf("guid:", StringComparison.Ordinal);
        if (marker < 0)
            return null;

        var span = line.AsSpan(marker + 5).TrimStart();
        if (span.Length < 32)
            return null;

        var candidate = span[..32].ToString();
        return UnityMetaFileHelper.IsValidGuid(candidate) ? candidate.ToLowerInvariant() : null;
    }

    private static long? TryParseInlineFileId(string line)
    {
        var marker = line.IndexOf("fileID:", StringComparison.Ordinal);
        if (marker < 0)
            return null;

        var span = line.AsSpan(marker + 7).TrimStart();
        var end = 0;
        while (end < span.Length && (span[end] == '-' || char.IsAsciiDigit(span[end])))
            end++;

        return end > 0 && long.TryParse(span[..end], NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var val)
            ? val
            : null;
    }

    private static string UnquoteScalar(string raw)
    {
        var trimmed = raw.Trim();
        if (trimmed.Length >= 2 &&
            ((trimmed[0] == '\'' && trimmed[^1] == '\'') || (trimmed[0] == '"' && trimmed[^1] == '"')))
        {
            return trimmed[1..^1];
        }

        return trimmed;
    }

    private static YamlMappingNode? GetDocumentBodyMapping(YamlMappingNode root)
    {
        foreach (var (_, value) in root.Children)
            return value as YamlMappingNode;
        return null;
    }

    private static string? GetScalarString(YamlMappingNode? mapping, YamlScalarNode key) =>
        mapping is not null && mapping.Children.TryGetValue(key, out var node) && node is YamlScalarNode scalar
            ? scalar.Value ?? string.Empty
            : null;

    private static string? GetNonEmptyScalarString(YamlMappingNode? mapping, YamlScalarNode key)
    {
        var val = GetScalarString(mapping, key);
        return string.IsNullOrEmpty(val) ? null : val;
    }

    private static int? GetScalarInt(YamlMappingNode? mapping, YamlScalarNode key)
    {
        var raw = GetScalarString(mapping, key);
        return raw is not null && int.TryParse(raw.Trim(), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var parsed)
            ? parsed
            : null;
    }

    private static long? GetRefFileId(YamlMappingNode? mapping, YamlScalarNode key)
    {
        if (mapping is not null &&
            mapping.Children.TryGetValue(key, out var node) &&
            UnityObjectRef.TryRead(node, out var reference))
        {
            return reference.FileId;
        }

        return null;
    }

    private static int IndexResources(SqliteConnection conn, SqliteTransaction tx, string upRoot, string pcAssets)
    {
        var resByStem = new Dictionary<string, string>(StringComparer.Ordinal);
        var resDir = Path.Combine(upRoot, "Assets", "Resources");
        if (Directory.Exists(resDir))
        {
            foreach (var file in Directory.EnumerateFiles(resDir, "*", SearchOption.AllDirectories)
                         .OrderBy(p => p, StringComparer.Ordinal))
            {
                if (file.EndsWith(".meta", StringComparison.OrdinalIgnoreCase))
                    continue;

                var rel = Path.GetRelativePath(resDir, file).Replace('\\', '/');
                var ext = Path.GetExtension(rel);
                var stem = ext.Length > 0 ? rel[..^ext.Length] : rel;
                resByStem[stem.ToLowerInvariant()] = $"Assets/Resources/{rel}";
            }
        }

        var rmPath = Path.Combine(pcAssets, "ResourceManager", "ResourceManager.json");
        if (!File.Exists(rmPath))
            return 0;

        using var rmStream = File.OpenRead(rmPath);
        using var doc = JsonDocument.Parse(rmStream);
        if (!doc.RootElement.TryGetProperty("m_Container", out var container) ||
            container.ValueKind != JsonValueKind.Object)
        {
            return 0;
        }

        // Deduplicate m_Container keys (last wins), matching JSON object dictionary semantics.
        var entries = new Dictionary<string, (string Collection, long PathId)>(StringComparer.Ordinal);
        foreach (var prop in container.EnumerateObject())
        {
            var val = prop.Value;
            var collection = val.ValueKind == JsonValueKind.Object &&
                             val.TryGetProperty("m_Collection", out var collElem) &&
                             collElem.ValueKind == JsonValueKind.String
                ? collElem.GetString() ?? string.Empty
                : string.Empty;
            var pathId = val.ValueKind == JsonValueKind.Object &&
                         val.TryGetProperty("m_PathID", out var pidElem) &&
                         pidElem.TryGetInt64(out var parsedPid)
                ? parsedPid
                : 0L;
            entries[prop.Name] = (collection, pathId);
        }

        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "INSERT INTO resources (resource_path, collection, path_id, asset_path) VALUES ($rpath, $coll, $pid, $apath);";
        var pRpath = cmd.Parameters.Add("$rpath", SqliteType.Text);
        var pColl = cmd.Parameters.Add("$coll", SqliteType.Text);
        var pPid = cmd.Parameters.Add("$pid", SqliteType.Integer);
        var pApath = cmd.Parameters.Add("$apath", SqliteType.Text);
        cmd.Prepare();

        foreach (var (rpath, (collection, pathId)) in entries)
        {
            pRpath.Value = rpath;
            pColl.Value = collection;
            pPid.Value = pathId;
            pApath.Value = resByStem.TryGetValue(rpath.ToLowerInvariant(), out var apath) ? apath : DBNull.Value;
            cmd.ExecuteNonQuery();
        }

        return entries.Count;
    }

    private static int IndexShaders(SqliteConnection conn, SqliteTransaction tx, string dataDir, string pcAssets)
    {
        var candidates = new List<string>();
        var shaderDir = Path.Combine(pcAssets, "Shader");
        if (Directory.Exists(shaderDir))
            candidates.AddRange(Directory.EnumerateFiles(shaderDir, "*.json").OrderBy(p => p, StringComparer.Ordinal));

        var resourcesDir = Path.Combine(pcAssets, "Resources");
        if (Directory.Exists(resourcesDir))
            candidates.AddRange(Directory.EnumerateFiles(resourcesDir, "*.json", SearchOption.AllDirectories).OrderBy(p => p, StringComparer.Ordinal));

        if (candidates.Count == 0)
            return 0;

        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            INSERT INTO shaders (name, json_path, fallback_name, subshader_count, keywords_json, properties_json, dependencies_json)
            VALUES ($name, $jpath, $fallback, $subCount, $kw, $props, $deps);
            """;
        var pName = cmd.Parameters.Add("$name", SqliteType.Text);
        var pJpath = cmd.Parameters.Add("$jpath", SqliteType.Text);
        var pFallback = cmd.Parameters.Add("$fallback", SqliteType.Text);
        var pSubCount = cmd.Parameters.Add("$subCount", SqliteType.Integer);
        var pKw = cmd.Parameters.Add("$kw", SqliteType.Text);
        var pProps = cmd.Parameters.Add("$props", SqliteType.Text);
        var pDeps = cmd.Parameters.Add("$deps", SqliteType.Text);
        cmd.Prepare();

        var count = 0;
        foreach (var sp in candidates)
        {
            JsonDocument doc;
            try
            {
                using var shaderStream = File.OpenRead(sp);
                doc = JsonDocument.Parse(shaderStream);
            }
            catch (JsonException)
            {
                continue;
            }

            using (doc)
            {
                if (doc.RootElement.ValueKind != JsonValueKind.Object ||
                    !doc.RootElement.TryGetProperty("m_ParsedForm", out var pf) ||
                    pf.ValueKind != JsonValueKind.Object)
                {
                    continue;
                }

                var name = GetNonEmptyJsonString(pf, "m_Name")
                           ?? GetNonEmptyJsonString(doc.RootElement, "m_Name")
                           ?? Path.GetFileNameWithoutExtension(sp);
                var fallback = GetNonEmptyJsonString(pf, "m_FallbackName") ?? string.Empty;
                var subCount = pf.TryGetProperty("m_SubShaders", out var subs) && subs.ValueKind == JsonValueKind.Array
                    ? subs.GetArrayLength()
                    : 0;
                var keywordsJson = pf.TryGetProperty("m_KeywordNames", out var kw)
                    ? SerializeElement(kw)
                    : "[]";
                var propsJson = pf.TryGetProperty("m_PropInfo", out var pi) &&
                                pi.ValueKind == JsonValueKind.Object &&
                                pi.TryGetProperty("m_Props", out var props)
                    ? SerializeElement(props)
                    : "[]";
                var depsJson = pf.TryGetProperty("m_Dependencies", out var deps)
                    ? SerializeElement(deps)
                    : "[]";

                pName.Value = name;
                pJpath.Value = PathSafety.GetRelativeUnixPath(dataDir, sp);
                pFallback.Value = fallback;
                pSubCount.Value = subCount;
                pKw.Value = keywordsJson;
                pProps.Value = propsJson;
                pDeps.Value = depsJson;
                cmd.ExecuteNonQuery();
                count++;
            }
        }

        return count;
    }

    private static string? GetNonEmptyJsonString(JsonElement obj, string propertyName)
    {
        if (obj.TryGetProperty(propertyName, out var elem) && elem.ValueKind == JsonValueKind.String)
        {
            var value = elem.GetString();
            if (!string.IsNullOrEmpty(value))
                return value;
        }

        return null;
    }

    private static string SerializeElement(JsonElement element) =>
        JsonSerializer.Serialize(element, UnescapedJsonOptions);

    private static int IndexSettings(SqliteConnection conn, SqliteTransaction tx, string dataDir, string pcAssets)
    {
        if (!Directory.Exists(pcAssets))
            return 0;

        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "INSERT INTO settings (category, name, json_path, json_body) VALUES ($cat, $name, $jpath, $body);";
        var pCat = cmd.Parameters.Add("$cat", SqliteType.Text);
        var pName = cmd.Parameters.Add("$name", SqliteType.Text);
        var pJpath = cmd.Parameters.Add("$jpath", SqliteType.Text);
        var pBody = cmd.Parameters.Add("$body", SqliteType.Text);
        cmd.Prepare();

        var count = 0;
        foreach (var cat in SettingsCategories)
        {
            var cdir = Path.Combine(pcAssets, cat);
            if (!Directory.Exists(cdir))
                continue;

            foreach (var jp in Directory.EnumerateFiles(cdir, "*.json").OrderBy(p => p, StringComparer.Ordinal))
            {
                pCat.Value = cat;
                pName.Value = Path.GetFileNameWithoutExtension(jp);
                pJpath.Value = PathSafety.GetRelativeUnixPath(dataDir, jp);
                pBody.Value = File.ReadAllText(jp);
                cmd.ExecuteNonQuery();
                count++;
            }
        }

        return count;
    }

    private static (Dictionary<string, long> ByPath, Dictionary<string, long> ByGuid) InsertAssets(
        SqliteConnection conn,
        SqliteTransaction tx,
        List<AssetRow> rows)
    {
        var byPath = new Dictionary<string, long>(rows.Count, StringComparer.Ordinal);
        var byGuid = new Dictionary<string, long>(rows.Count, StringComparer.Ordinal);

        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            INSERT INTO assets (guid, asset_path, name, kind, byte_size)
            VALUES ($guid, $path, $name, $kind, $size);
            SELECT last_insert_rowid();
            """;
        var pGuid = cmd.Parameters.Add("$guid", SqliteType.Text);
        var pPath = cmd.Parameters.Add("$path", SqliteType.Text);
        var pName = cmd.Parameters.Add("$name", SqliteType.Text);
        var pKind = cmd.Parameters.Add("$kind", SqliteType.Text);
        var pSize = cmd.Parameters.Add("$size", SqliteType.Integer);
        cmd.Prepare();

        foreach (var row in rows)
        {
            pGuid.Value = row.Guid is not null ? row.Guid : DBNull.Value;
            pPath.Value = row.AssetPath;
            pName.Value = row.Name;
            pKind.Value = row.Kind;
            pSize.Value = row.ByteSize;
            var id = (long)cmd.ExecuteScalar()!;
            byPath[row.AssetPath] = id;
            if (row.Guid is not null)
                byGuid[row.Guid] = id;
        }

        return (byPath, byGuid);
    }

    private static void InsertScripts(SqliteConnection conn, SqliteTransaction tx, List<UnityScriptRow> rows)
    {
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            INSERT INTO scripts (guid, file_id, assembly, namespace, class_name, full_name, script_path)
            VALUES ($guid, $fid, $asm, $ns, $cls, $full, $path);
            """;
        var pGuid = cmd.Parameters.Add("$guid", SqliteType.Text);
        var pFid = cmd.Parameters.Add("$fid", SqliteType.Integer);
        var pAsm = cmd.Parameters.Add("$asm", SqliteType.Text);
        var pNs = cmd.Parameters.Add("$ns", SqliteType.Text);
        var pCls = cmd.Parameters.Add("$cls", SqliteType.Text);
        var pFull = cmd.Parameters.Add("$full", SqliteType.Text);
        var pPath = cmd.Parameters.Add("$path", SqliteType.Text);
        cmd.Prepare();

        foreach (var row in rows)
        {
            pGuid.Value = row.Guid;
            pFid.Value = row.FileId;
            pAsm.Value = row.Assembly;
            pNs.Value = row.Namespace;
            pCls.Value = row.ClassName;
            pFull.Value = row.FullName;
            pPath.Value = row.ScriptPath;
            cmd.ExecuteNonQuery();
        }
    }

    private static void InsertLayers(SqliteConnection conn, SqliteTransaction tx, Dictionary<int, string> layers)
    {
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "INSERT INTO layers (layer_index, name) VALUES ($idx, $name);";
        var pIdx = cmd.Parameters.Add("$idx", SqliteType.Integer);
        var pName = cmd.Parameters.Add("$name", SqliteType.Text);
        cmd.Prepare();

        foreach (var (idx, name) in layers.OrderBy(kv => kv.Key))
        {
            pIdx.Value = idx;
            pName.Value = name;
            cmd.ExecuteNonQuery();
        }
    }

    private readonly record struct AssetRow(string? Guid, string AssetPath, string Name, string Kind, long ByteSize);

    private readonly record struct GameObjectRaw(string Name, int? Layer, string? Tag, int? IsActive, int LineStart);

    private readonly record struct ComponentParsedMeta(
        long? GoFileId,
        string? Name,
        int? Enabled,
        string? ScriptGuid,
        long? ScriptFileId,
        string? ScriptName,
        List<(string FieldPath, string Guid, long FileId)> Refs);
}
