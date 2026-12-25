using System.Buffers;
using System.Globalization;
using System.Text.Encodings.Web;
using System.Text.Json;
using JetBrains.Annotations;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;
using Sfm.Common.Services;
using Sfm.Tools.Services.Unity.Shaders;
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
    int Settings,
    int ComputeShaders = 0);

public sealed class UnityAssetIndexService(ILogger<UnityAssetIndexService> logger)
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
        var computeShaders = 0;
        var settings = 0;

        SqliteIndexHelper.BuildAtomic(fullOutput, UnityAssetSchema.CreateTablesSql, (conn, tx) =>
        {
            var (assetIdByPath, assetIdByGuid) = InsertAssets(conn, tx, assetRows);
            InsertScripts(conn, tx, scriptRows);
            InsertLayers(conn, tx, layerNames);

            (containers, gameObjects, components, assetRefs, computeShaders) = IndexContainers(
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
                ("count_compute_shaders", computeShaders.ToString(CultureInfo.InvariantCulture)),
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
            settings,
            computeShaders);

        _logger.LogInformation(
            "Built {OutputPath}: {Assets} assets, {Scripts} scripts, {Containers} containers, {GameObjects} gameobjects, {Components} components, {Refs} refs, {Shaders} shaders, {ComputeShaders} compute shaders",
            summary.OutputPath, summary.Assets, summary.Scripts, summary.Containers,
            summary.GameObjects, summary.Components, summary.AssetRefs, summary.Shaders, summary.ComputeShaders);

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
                    "ComputeShader" => "compute_shader",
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

    private (int Containers, int GameObjects, int Components, int AssetRefs, int ComputeShaders) IndexContainers(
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
        using var insertContainer = new PreparedInsert(conn, tx, "containers",
            [("asset_id", SqliteType.Integer), ("asset_path", SqliteType.Text), ("kind", SqliteType.Text), ("gameobject_count", SqliteType.Integer), ("component_count", SqliteType.Integer)],
            returningId: true);
        using var insertGo = new PreparedInsert(conn, tx, "gameobjects",
            [("container_id", SqliteType.Integer), ("file_id", SqliteType.Integer), ("name", SqliteType.Text), ("parent_file_id", SqliteType.Integer), ("hierarchy_path", SqliteType.Text), ("layer", SqliteType.Integer), ("layer_name", SqliteType.Text), ("tag", SqliteType.Text), ("is_active", SqliteType.Integer), ("line_start", SqliteType.Integer)],
            returningId: true);
        using var insertComp = new PreparedInsert(conn, tx, "components",
            [("container_id", SqliteType.Integer), ("file_id", SqliteType.Integer), ("go_id", SqliteType.Integer), ("class_id", SqliteType.Integer), ("unity_type", SqliteType.Text), ("script_guid", SqliteType.Text), ("script_file_id", SqliteType.Integer), ("script_name", SqliteType.Text), ("name", SqliteType.Text), ("enabled", SqliteType.Integer), ("line_start", SqliteType.Integer), ("line_end", SqliteType.Integer), ("yaml_body", SqliteType.Text)],
            returningId: true);
        using var insertRef = new PreparedInsert(conn, tx, "asset_refs",
            [("container_id", SqliteType.Integer), ("component_id", SqliteType.Integer), ("field_name", SqliteType.Text), ("target_guid", SqliteType.Text), ("target_file_id", SqliteType.Integer), ("target_asset_id", SqliteType.Integer), ("target_path", SqliteType.Text), ("target_script_name", SqliteType.Text)]);
        using var insertCompute = new PreparedInsert(conn, tx, "compute_shaders",
            [("name", SqliteType.Text), ("guid", SqliteType.Text), ("asset_path", SqliteType.Text), ("kernels_json", SqliteType.Text), ("kernel_count", SqliteType.Integer), ("variant_count", SqliteType.Integer)]);

        var containerCount = 0;
        var goTotal = 0;
        var compTotal = 0;
        var refTotal = 0;
        var computeTotal = 0;
        var indexedComputePaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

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
                    parsedMeta[i] = ExtractNoiseHeaderMeta(doc.RawBody);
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
                    var fallback = ExtractNoiseHeaderMeta(doc.RawBody);
                    if (ut == "GameObject")
                    {
                        var goName = fallback.Name ?? string.Empty;
                        goRaw[fid] = new GameObjectRaw(goName, null, null, null, doc.LineStart);
                        parsedMeta[i] = new ComponentParsedMeta(fid, goName, null, null, null, null, []);
                    }
                    else
                    {
                        parsedMeta[i] = fallback;
                    }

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
                    parsedMeta[i] = new ComponentParsedMeta(fid, name, null, null, null, null, refs);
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

            var containerId = insertContainer.ExecuteScalarId(
                assetIdByPath[asset.AssetPath], asset.AssetPath, containerKind, goRaw.Count, docs.Count);
            containerCount++;

            var goIdByFid = new Dictionary<long, long>(goRaw.Count);
            foreach (var (goFid, go) in goRaw)
            {
                var layerName = go.Layer is { } layerIdx
                    ? layerNames.GetValueOrDefault(layerIdx, string.Empty)
                    : null;
                var gid = insertGo.ExecuteScalarId(
                    containerId, goFid, go.Name, goParentGo.GetValueOrDefault(goFid), GetHierarchy(goFid),
                    go.Layer, layerName, go.Tag, go.IsActive, go.LineStart);
                goIdByFid[goFid] = gid;
                goTotal++;
            }

            for (var i = 0; i < docs.Count; i++)
            {
                var doc = docs[i];
                var ut = doc.UnityType;
                var fid = doc.FileId!.Value;
                var meta = parsedMeta[i];
                long? goId = meta.GoFileId is { } gf && goIdByFid.TryGetValue(gf, out var gid) ? gid : null;
                var yamlBody = UnityAssetBodyCompactor.Compact(doc.RawBody, doc.LineStart, ut, meta.ScriptName);

                var compId = insertComp.ExecuteScalarId(
                    containerId, fid, goId, doc.ClassId!.Value, ut,
                    meta.ScriptGuid, meta.ScriptFileId, meta.ScriptName, meta.Name, meta.Enabled,
                    doc.LineStart, doc.LineEnd, yamlBody);
                compTotal++;

                if ((doc.ClassId == 72 || ut == "ComputeShader") && indexedComputePaths.Add(asset.AssetPath))
                {
                    var fallbackName = Path.GetFileNameWithoutExtension(asset.AssetPath);
                    var csSummary = UnityComputeAssetParser.TrySummarizeBody(doc.RawBody, fallbackName);
                    var csName = csSummary?.Name ?? meta.Name ?? fallbackName;
                    var kernelNames = csSummary?.KernelNames ?? [];
                    var kernelsJson = JsonSerializer.Serialize(kernelNames, UnescapedJsonOptions);
                    insertCompute.Execute(
                        csName,
                        asset.Guid,
                        asset.AssetPath,
                        kernelsJson,
                        kernelNames.Count,
                        csSummary?.VariantCount ?? 0);
                    computeTotal++;
                }

                foreach (var (fieldPath, tguid, tfid) in meta.Refs)
                {
                    long? taid = assetIdByGuid.TryGetValue(tguid, out var resolvedAid) ? resolvedAid : null;
                    var tpath = guidToPath.GetValueOrDefault(tguid) ?? BuiltinGuids.GetValueOrDefault(tguid);
                    var tsname = scriptLookup.GetValueOrDefault((tguid, tfid));
                    insertRef.Execute(containerId, compId, fieldPath, tguid, tfid, taid, tpath, tsname);
                    refTotal++;
                }
            }
        }

        return (containerCount, goTotal, compTotal, refTotal, computeTotal);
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

    private static ComponentParsedMeta ExtractNoiseHeaderMeta(string? rawBody)
    {
        if (string.IsNullOrEmpty(rawBody))
            return new ComponentParsedMeta(null, null, null, null, null, null, []);

        long? goFid = null;
        string? name = null;
        int? enabled = null;

        using var reader = new StringReader(rawBody);
        for (var i = 0; i < 32 && reader.ReadLine() is { } line; i++)
        {
            if (line.Length <= 2 || line[0] != ' ' || line[1] != ' ' || line[2] == ' ')
                continue;

            var trimmed = line.AsSpan(2);
            if (goFid is null && trimmed.StartsWith("m_GameObject:", StringComparison.Ordinal))
            {
                if (TryParseInlineFileId(trimmed) is { } v && v != 0)
                    goFid = v;
            }
            else if (name is null && trimmed.StartsWith("m_Name:", StringComparison.Ordinal))
            {
                var val = trimmed[7..].Trim().Trim(['\'', '"']);
                if (!val.IsEmpty)
                    name = val.ToString();
            }
            else if (enabled is null && trimmed.StartsWith("m_Enabled:", StringComparison.Ordinal))
            {
                if (int.TryParse(trimmed[10..].Trim(), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var en))
                    enabled = en;
            }
        }

        return new ComponentParsedMeta(goFid, name, enabled, null, null, null, []);
    }

    private static long? TryParseInlineFileId(ReadOnlySpan<char> line)
    {
        var marker = line.IndexOf("fileID:", StringComparison.Ordinal);
        if (marker < 0)
            return null;

        var span = line[(marker + 7)..].TrimStart();
        var end = 0;
        while (end < span.Length && (span[end] == '-' || char.IsAsciiDigit(span[end])))
            end++;

        return end > 0 && long.TryParse(span[..end], NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var val)
            ? val
            : null;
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

        using var insert = new PreparedInsert(conn, tx, "resources",
            [("resource_path", SqliteType.Text), ("collection", SqliteType.Text), ("path_id", SqliteType.Integer), ("asset_path", SqliteType.Text)]);

        foreach (var (rpath, (collection, pathId)) in entries)
            insert.Execute(rpath, collection, pathId, resByStem.GetValueOrDefault(rpath.ToLowerInvariant()));

        return entries.Count;
    }

    private static int IndexShaders(SqliteConnection conn, SqliteTransaction tx, string dataDir, string pcAssets)
    {
        var candidates = new List<string>();
        var shaderDir = Path.Combine(pcAssets, "Shader");
        if (Directory.Exists(shaderDir))
            candidates.AddRange(Directory.EnumerateFiles(shaderDir, "*.json", SearchOption.AllDirectories).OrderBy(p => p, StringComparer.Ordinal));

        var resourcesDir = Path.Combine(pcAssets, "Resources");
        if (Directory.Exists(resourcesDir))
            candidates.AddRange(Directory.EnumerateFiles(resourcesDir, "*.json", SearchOption.AllDirectories).OrderBy(p => p, StringComparer.Ordinal));

        if (candidates.Count == 0)
            return 0;

        using var insert = new PreparedInsert(conn, tx, "shaders",
            [("name", SqliteType.Text), ("json_path", SqliteType.Text), ("fallback_name", SqliteType.Text), ("subshader_count", SqliteType.Integer), ("keywords_json", SqliteType.Text), ("properties_json", SqliteType.Text), ("dependencies_json", SqliteType.Text)]);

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

                insert.Execute(name, PathSafety.GetRelativeUnixPath(dataDir, sp), fallback, subCount, keywordsJson, propsJson, depsJson);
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

        using var insert = new PreparedInsert(conn, tx, "settings",
            [("category", SqliteType.Text), ("name", SqliteType.Text), ("json_path", SqliteType.Text), ("json_body", SqliteType.Text)]);

        var count = 0;
        foreach (var cat in SettingsCategories)
        {
            var cdir = Path.Combine(pcAssets, cat);
            if (!Directory.Exists(cdir))
                continue;

            foreach (var jp in Directory.EnumerateFiles(cdir, "*.json", SearchOption.AllDirectories).OrderBy(p => p, StringComparer.Ordinal))
            {
                insert.Execute(cat, Path.GetFileNameWithoutExtension(jp), PathSafety.GetRelativeUnixPath(dataDir, jp), File.ReadAllText(jp));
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

        using var insert = new PreparedInsert(conn, tx, "assets",
            [("guid", SqliteType.Text), ("asset_path", SqliteType.Text), ("name", SqliteType.Text), ("kind", SqliteType.Text), ("byte_size", SqliteType.Integer)],
            returningId: true);

        foreach (var row in rows)
        {
            var id = insert.ExecuteScalarId(row.Guid, row.AssetPath, row.Name, row.Kind, row.ByteSize);
            byPath[row.AssetPath] = id;
            if (row.Guid is not null)
                byGuid[row.Guid] = id;
        }

        return (byPath, byGuid);
    }

    private static void InsertScripts(SqliteConnection conn, SqliteTransaction tx, List<UnityScriptRow> rows)
    {
        using var insert = new PreparedInsert(conn, tx, "scripts",
            [("guid", SqliteType.Text), ("file_id", SqliteType.Integer), ("assembly", SqliteType.Text), ("namespace", SqliteType.Text), ("class_name", SqliteType.Text), ("full_name", SqliteType.Text), ("script_path", SqliteType.Text)]);

        foreach (var row in rows)
            insert.Execute(row.Guid, row.FileId, row.Assembly, row.Namespace, row.ClassName, row.FullName, row.ScriptPath);
    }

    private static void InsertLayers(SqliteConnection conn, SqliteTransaction tx, Dictionary<int, string> layers)
    {
        using var insert = new PreparedInsert(conn, tx, "layers",
            [("layer_index", SqliteType.Integer), ("name", SqliteType.Text)]);

        foreach (var (idx, name) in layers.OrderBy(kv => kv.Key))
            insert.Execute(idx, name);
    }

    private sealed class PreparedInsert : IDisposable
    {
        private readonly SqliteCommand _cmd;
        private readonly SqliteParameter[] _parameters;

        public PreparedInsert(
            SqliteConnection conn,
            SqliteTransaction tx,
            string table,
            (string Column, SqliteType Type)[] columns,
            bool returningId = false)
        {
            _cmd = conn.CreateCommand();
            _cmd.Transaction = tx;
            var cols = string.Join(", ", columns.Select(static c => c.Column));
            var vals = string.Join(", ", columns.Select(static (_, i) => $"$p{i}"));
            _cmd.CommandText = returningId
                ? $"INSERT INTO {table} ({cols}) VALUES ({vals}); SELECT last_insert_rowid();"
                : $"INSERT INTO {table} ({cols}) VALUES ({vals});";
            _parameters = new SqliteParameter[columns.Length];
            for (var i = 0; i < columns.Length; i++)
                _parameters[i] = _cmd.Parameters.Add($"$p{i}", columns[i].Type);
            _cmd.Prepare();
        }

        public void Execute(params ReadOnlySpan<object?> values)
        {
            for (var i = 0; i < values.Length; i++)
                _parameters[i].Value = values[i] ?? DBNull.Value;
            _cmd.ExecuteNonQuery();
        }

        public long ExecuteScalarId(params ReadOnlySpan<object?> values)
        {
            for (var i = 0; i < values.Length; i++)
                _parameters[i].Value = values[i] ?? DBNull.Value;
            return (long)_cmd.ExecuteScalar()!;
        }

        public void Dispose() => _cmd.Dispose();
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
