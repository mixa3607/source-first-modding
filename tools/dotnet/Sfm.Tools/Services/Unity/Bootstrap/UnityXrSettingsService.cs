using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using JetBrains.Annotations;
using Sfm.Common.Services;
using Sfm.Tools.Services.Unity.Yaml;
using YamlDotNet.Core;
using YamlDotNet.Core.Events;
using YamlDotNet.RepresentationModel;

namespace Sfm.Tools.Services.Unity.Bootstrap;

[UsedImplicitly(ImplicitUseTargetFlags.WithMembers)]
public sealed record XrEditorSettingsFixResult(
    int GeneralSettingsUpgraded,
    int OpenXrPackageSettingsCreated,
    int EditorBuildSettingsEntriesAdded,
    IReadOnlyList<string>? Warnings = null);

public sealed class UnityXrSettingsService(UnityProjectFixesService fixes)
{
    private const string XrManagementPackageName = "com.unity.xr.management";
    private const string OpenXrPackageName = "com.unity.xr.openxr";
    private const string CanonicalPerBuildTargetScriptGuid = "d2dc886499c26824283350fa532d087d";
    private const string CanonicalGeneralSettingsScriptGuid = "d236b7d11115f2143951f1e14045df39";
    private const string CanonicalOpenXrPackageSettingsScriptGuid = "9f0ebc320a151d3408ea1e9fce54d40e";
    private const string CanonicalOpenXrSettingsScriptGuid = "b5a1f07dc5afe854f9f12a4194aca3fb";
    private const string XrManagementConfigKey = "com.unity.xr.management.loader_settings";
    private const string OpenXrConfigKey = "com.unity.xr.openxr.settings4";
    private const string OpenXrPackageSettingsRelPath = "Assets/XR/Settings/OpenXR Package Settings.asset";
    private const long MainAssetFileId = 11400000L;
    private const long EmbeddedGeneralSettingsFileId = 11400001L;

    private readonly UnityProjectFixesService _fixes = fixes;

    public XrEditorSettingsFixResult EnsureXrEditorBuildSettings(string projectDir, bool dryRun)
    {
        var fullProjectDir = PathSafety.NormalizeDirectoryPath(projectDir);
        var assetsDir = Path.Combine(fullProjectDir, "Assets");
        var editorBuildSettingsPath = Path.Combine(fullProjectDir, "ProjectSettings", "EditorBuildSettings.asset");
        if (!Directory.Exists(assetsDir) || !File.Exists(editorBuildSettingsPath))
            return new XrEditorSettingsFixResult(0, 0, 0);

        var scriptGuids = DiscoverXrScriptGuids(fullProjectDir);
        var scan = ScanXrAssets(assetsDir, scriptGuids);

        var generalSettingsUpgraded = 0;
        var openXrPackageSettingsCreated = 0;

        var perBuildTargetGuid = scan.ExistingPerBuildTargetGuid;
        if (perBuildTargetGuid is null &&
            scan.StandaloneGeneralSettings is { } standaloneGeneral &&
            scriptGuids.PerBuildTarget is { } perBuildTargetScriptGuid)
        {
            if (!dryRun)
                UpgradeGeneralSettingsToPerBuildTargetInPlace(standaloneGeneral, perBuildTargetScriptGuid);
            perBuildTargetGuid = standaloneGeneral.Guid;
            generalSettingsUpgraded = 1;
        }

        var openXrPackageSettingsGuid = scan.ExistingOpenXrPackageSettingsGuid;
        if (openXrPackageSettingsGuid is null &&
            scan.StandaloneOpenXrSettings is { } standaloneOpenXr &&
            scriptGuids.OpenXrPackageSettings is { } openXrPkgScriptGuid)
        {
            openXrPackageSettingsGuid = EnsureOpenXrPackageSettingsAsset(
                fullProjectDir, openXrPkgScriptGuid, standaloneOpenXr.Guid, dryRun);
            openXrPackageSettingsCreated = 1;
        }

        var desiredEntries = new Dictionary<string, string>(StringComparer.Ordinal);
        if (perBuildTargetGuid is not null)
            desiredEntries[XrManagementConfigKey] = perBuildTargetGuid;
        if (openXrPackageSettingsGuid is not null)
            desiredEntries[OpenXrConfigKey] = openXrPackageSettingsGuid;

        List<string>? warnings = null;
        if (scan.ExistingPerBuildTargetGuid is not null &&
            scan.ExistingPerBuildTargetHasNullManager &&
            scan.ExistingPerBuildTargetPath is not null &&
            scan.ExistingManagerSettingsPath is not null)
        {
            var pbtRel = PathSafety.GetRelativeUnixPath(fullProjectDir, scan.ExistingPerBuildTargetPath);
            var mgrRel = PathSafety.GetRelativeUnixPath(fullProjectDir, scan.ExistingManagerSettingsPath);
            warnings =
            [
                $"XRGeneralSettingsPerBuildTarget '{pbtRel}' has embedded XRGeneralSettings with m_LoaderManagerInstance={{fileID: 0}}, while an exported XRManagerSettings exists at '{mgrRel}'. Re-run bootstrap prepare from a clean export or re-link m_LoaderManagerInstance.",
            ];
        }

        if (desiredEntries.Count == 0)
            return new XrEditorSettingsFixResult(generalSettingsUpgraded, openXrPackageSettingsCreated, 0, warnings);

        var entriesAdded = PatchEditorBuildSettingsConfigObjects(
            editorBuildSettingsPath, desiredEntries, scan.ExistingAssetGuids, dryRun);
        return new XrEditorSettingsFixResult(generalSettingsUpgraded, openXrPackageSettingsCreated, entriesAdded, warnings);
    }

    private sealed record XrScriptGuids(
        string? PerBuildTarget,
        string? GeneralSettings,
        string? OpenXrPackageSettings,
        string? OpenXrSettings);

    private sealed record XrAssetCandidate(
        string FilePath,
        string Guid,
        string Name,
        bool HasNonZeroPayload,
        UnityYamlFile Yaml,
        UnityYamlDocument MainDocument);

    private sealed record XrAssetScan(
        string? ExistingPerBuildTargetGuid,
        string? ExistingPerBuildTargetPath,
        bool ExistingPerBuildTargetHasNullManager,
        string? ExistingManagerSettingsPath,
        XrAssetCandidate? StandaloneGeneralSettings,
        string? ExistingOpenXrPackageSettingsGuid,
        XrAssetCandidate? StandaloneOpenXrSettings,
        HashSet<string> ExistingAssetGuids);

    private static XrScriptGuids DiscoverXrScriptGuids(string projectDir)
    {
        string? perBuildTarget = null;
        string? generalSettings = null;
        string? openXrPkgSettings = null;
        string? openXrSettings = null;

        string[] searchRoots =
        [
            Path.Combine(projectDir, "Library", "PackageCache"),
            Path.Combine(projectDir, "Packages"),
            Path.Combine(projectDir, "Assets"),
        ];

        foreach (var root in searchRoots.Where(Directory.Exists))
        {
            foreach (var file in Directory.EnumerateFiles(root, "*Settings*.cs", SearchOption.AllDirectories)
                         .OrderBy(p => p, StringComparer.Ordinal))
            {
                switch (Path.GetFileName(file))
                {
                    case "XRGeneralSettingsPerBuildTarget.cs" when perBuildTarget is null:
                        perBuildTarget = TryReadScriptGuidWithClass(file, "class XRGeneralSettingsPerBuildTarget");
                        break;
                    case "XRGeneralSettings.cs" when generalSettings is null:
                        generalSettings = TryReadScriptGuidWithClass(file, "class XRGeneralSettings");
                        break;
                    case "OpenXRPackageSettings.cs" when openXrPkgSettings is null:
                        openXrPkgSettings = TryReadScriptGuidWithClass(file, "class OpenXRPackageSettings");
                        break;
                    case "OpenXRSettings.cs" when openXrSettings is null:
                        openXrSettings = TryReadScriptGuidWithClass(file, "class OpenXRSettings");
                        break;
                }
            }
        }

        if (perBuildTarget is null || generalSettings is null || openXrPkgSettings is null || openXrSettings is null)
        {
            var manifestDeps = TryReadManifestDependencyNames(projectDir);
            if (manifestDeps.Contains(XrManagementPackageName))
            {
                perBuildTarget ??= CanonicalPerBuildTargetScriptGuid;
                generalSettings ??= CanonicalGeneralSettingsScriptGuid;
            }

            if (manifestDeps.Contains(OpenXrPackageName))
            {
                openXrPkgSettings ??= CanonicalOpenXrPackageSettingsScriptGuid;
                openXrSettings ??= CanonicalOpenXrSettingsScriptGuid;
            }
        }

        return new XrScriptGuids(perBuildTarget, generalSettings, openXrPkgSettings, openXrSettings);
    }

    private static string? TryReadScriptGuidWithClass(string csFilePath, string classMarker) =>
        UnityMetaFileHelper.TryReadGuid(csFilePath + ".meta") is { } guid &&
        File.ReadAllText(csFilePath).Contains(classMarker, StringComparison.Ordinal)
            ? guid
            : null;

    private static HashSet<string> TryReadManifestDependencyNames(string projectDir)
    {
        var deps = new HashSet<string>(StringComparer.Ordinal);
        var manifestPath = Path.Combine(projectDir, "Packages", "manifest.json");
        if (!File.Exists(manifestPath))
            return deps;

        try
        {
            if (JsonNode.Parse(File.ReadAllText(manifestPath)) is JsonObject root &&
                root.TryGetPropertyValue("dependencies", out var depsNode) &&
                depsNode is JsonObject depsObj)
            {
                foreach (var (pkg, _) in depsObj)
                    deps.Add(pkg);
            }
        }
        catch (Exception ex) when (ex is IOException or JsonException)
        {
            // Ignore malformed or unreadable manifest.json during best-effort fallback discovery.
        }

        return deps;
    }

    private static XrAssetScan ScanXrAssets(string assetsDir, XrScriptGuids scriptGuids)
    {
        string? existingPerBuildTargetGuid = null;
        string? existingPerBuildTargetPath = null;
        var existingPerBuildTargetHasNullManager = false;
        string? existingManagerSettingsPath = null;
        XrAssetCandidate? standaloneGeneral = null;
        string? existingOpenXrPkgGuid = null;
        XrAssetCandidate? standaloneOpenXr = null;

        var existingAssetGuids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var possibleWrappers = new List<(string Guid, string FilePath, HashSet<string> ValueRefGuids)>();
        var generalGuids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var nullManagerGeneralGuids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var openXrGuids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var file in Directory.EnumerateFiles(assetsDir, "*.asset", SearchOption.AllDirectories)
                     .OrderBy(p => p, StringComparer.Ordinal))
        {
            var guid = UnityMetaFileHelper.TryReadGuid(file + ".meta");
            if (guid is null)
                continue;

            existingAssetGuids.Add(guid);
            if (!AssetMatchesAnyXrMarker(file, scriptGuids) ||
                !UnityYamlFile.TryLoad(file, out var yaml) || yaml is null || yaml.Documents.Count == 0)
            {
                continue;
            }

            var mainDoc = yaml.Documents.FirstOrDefault(d => d.FileId == MainAssetFileId && d.UnityType == "MonoBehaviour")
                          ?? yaml.Documents.FirstOrDefault(d => d.UnityType == "MonoBehaviour");
            var body = mainDoc is not null ? GetMonoBehaviourBody(mainDoc) : null;
            if (mainDoc is null || body is null)
                continue;

            var scriptGuid = TryReadObjectRef(body, "m_Script", out var scriptRef) ? scriptRef.Guid : null;
            var assetName = GetScalarString(body, "m_Name") is { Length: > 0 } n
                ? n
                : Path.GetFileNameWithoutExtension(file);

            if (existingManagerSettingsPath is null && HasAllKeys(body, "m_Loaders", "m_AutomaticLoading", "m_AutomaticRunning"))
                existingManagerSettingsPath = file;

            var isPerBuildTargetByScript = GuidEquals(scriptGuid, scriptGuids.PerBuildTarget);
            var hasKeysAndValues = HasAllKeys(body, "Keys", "Values");
            var embeddedGeneralDocs = yaml.Documents
                .Where(d => d != mainDoc && d.UnityType == "MonoBehaviour")
                .Select(GetMonoBehaviourBody)
                .Where(subBody => subBody is not null && HasAllKeys(subBody, "m_LoaderManagerInstance", "m_InitManagerOnStart"))
                .ToList();

            if (isPerBuildTargetByScript || (hasKeysAndValues && embeddedGeneralDocs.Count > 0))
            {
                if (existingPerBuildTargetGuid is null)
                {
                    existingPerBuildTargetGuid = guid;
                    existingPerBuildTargetPath = file;
                    existingPerBuildTargetHasNullManager = embeddedGeneralDocs.Any(subBody =>
                        subBody is not null &&
                        TryReadObjectRef(subBody, "m_LoaderManagerInstance", out var mgrRef) &&
                        mgrRef.FileId == 0);
                }

                continue;
            }

            if (GuidEquals(scriptGuid, scriptGuids.OpenXrPackageSettings))
            {
                existingOpenXrPkgGuid ??= guid;
                continue;
            }

            if (HasAllKeys(body, "m_LoaderManagerInstance", "m_InitManagerOnStart"))
            {
                generalGuids.Add(guid);
                var hasManager = TryReadObjectRef(body, "m_LoaderManagerInstance", out var mgrRef) && mgrRef.FileId != 0;
                if (!hasManager)
                    nullManagerGeneralGuids.Add(guid);
                if (standaloneGeneral is null || (!standaloneGeneral.HasNonZeroPayload && hasManager))
                    standaloneGeneral = new XrAssetCandidate(file, guid, assetName, hasManager, yaml, mainDoc);
                continue;
            }

            if (GuidEquals(scriptGuid, scriptGuids.OpenXrSettings) ||
                HasAllKeys(body, "features", "m_renderMode", "m_depthSubmissionMode"))
            {
                openXrGuids.Add(guid);
                var hasFeatures = body.Children.TryGetValue(new YamlScalarNode("features"), out var featNode) &&
                                  featNode is YamlSequenceNode { Children.Count: > 0 };
                if (standaloneOpenXr is null || (!standaloneOpenXr.HasNonZeroPayload && hasFeatures))
                    standaloneOpenXr = new XrAssetCandidate(file, guid, assetName, hasFeatures, yaml, mainDoc);
                continue;
            }

            if (hasKeysAndValues &&
                body.Children.TryGetValue(new YamlScalarNode("Values"), out var valsNode) &&
                valsNode is YamlSequenceNode seq)
            {
                var refGuids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (var item in seq.Children)
                {
                    if (UnityObjectRef.TryRead(item, out var itemRef) && !string.IsNullOrEmpty(itemRef.Guid))
                        refGuids.Add(itemRef.Guid);
                }

                if (refGuids.Count > 0)
                    possibleWrappers.Add((guid, file, refGuids));
            }
        }

        foreach (var (wrapperGuid, wrapperPath, refGuids) in possibleWrappers)
        {
            if (existingPerBuildTargetGuid is null && refGuids.Overlaps(generalGuids))
            {
                existingPerBuildTargetGuid = wrapperGuid;
                existingPerBuildTargetPath = wrapperPath;
                existingPerBuildTargetHasNullManager = refGuids.Overlaps(nullManagerGeneralGuids);
            }

            if (existingOpenXrPkgGuid is null && refGuids.Overlaps(openXrGuids))
                existingOpenXrPkgGuid = wrapperGuid;
        }

        return new XrAssetScan(
            existingPerBuildTargetGuid,
            existingPerBuildTargetPath,
            existingPerBuildTargetHasNullManager,
            existingManagerSettingsPath,
            standaloneGeneral,
            existingOpenXrPkgGuid,
            standaloneOpenXr,
            existingAssetGuids);
    }

    private static bool AssetMatchesAnyXrMarker(string filePath, XrScriptGuids scriptGuids)
    {
        const int HeaderCheckBytes = 4096;
        using var fs = File.OpenRead(filePath);
        var headerBuf = new byte[Math.Min(HeaderCheckBytes, (int)Math.Min(fs.Length, HeaderCheckBytes))];
        var headerRead = fs.Read(headerBuf, 0, headerBuf.Length);
        if (headerRead <= 0 || headerBuf.AsSpan(0, headerRead).IndexOf((byte)0) >= 0)
            return false;

        var headerText = Encoding.UTF8.GetString(headerBuf, 0, headerRead);
        if (!headerText.Contains("MonoBehaviour:", StringComparison.Ordinal))
            return false;

        var hasKeys = headerText.Contains("Keys:", StringComparison.Ordinal);
        var hasValues = headerText.Contains("Values:", StringComparison.Ordinal);
        if (MatchesXrMarkerText(headerText, scriptGuids) || (hasKeys && hasValues))
            return true;

        if (fs.Length <= headerRead)
            return false;

        // Large MonoBehaviour assets (e.g. OpenXRSettings with 65+ features) may place fields beyond 4 KB.
        fs.Position = 0;
        using var reader = new StreamReader(fs, Encoding.UTF8, detectEncodingFromByteOrderMarks: true, bufferSize: 4096, leaveOpen: true);
        while (reader.ReadLine() is { } line)
        {
            if (MatchesXrMarkerText(line, scriptGuids))
                return true;

            hasKeys |= line.Contains("Keys:", StringComparison.Ordinal);
            hasValues |= line.Contains("Values:", StringComparison.Ordinal);
            if (hasKeys && hasValues)
                return true;
        }

        return false;
    }

    private static bool MatchesXrMarkerText(string text, XrScriptGuids scriptGuids) =>
        text.Contains("m_LoaderManagerInstance:", StringComparison.Ordinal) ||
        text.Contains("m_depthSubmissionMode:", StringComparison.Ordinal) ||
        text.Contains("features:", StringComparison.Ordinal) ||
        text.Contains("m_Loaders:", StringComparison.Ordinal) ||
        (scriptGuids.PerBuildTarget is not null && text.Contains(scriptGuids.PerBuildTarget, StringComparison.OrdinalIgnoreCase)) ||
        (scriptGuids.GeneralSettings is not null && text.Contains(scriptGuids.GeneralSettings, StringComparison.OrdinalIgnoreCase)) ||
        (scriptGuids.OpenXrPackageSettings is not null && text.Contains(scriptGuids.OpenXrPackageSettings, StringComparison.OrdinalIgnoreCase)) ||
        (scriptGuids.OpenXrSettings is not null && text.Contains(scriptGuids.OpenXrSettings, StringComparison.OrdinalIgnoreCase));

    private static void UpgradeGeneralSettingsToPerBuildTargetInPlace(
        XrAssetCandidate candidate,
        string perBuildTargetScriptGuid)
    {
        var usedFileIds = new HashSet<long> { MainAssetFileId };
        foreach (var doc in candidate.Yaml.Documents)
        {
            if (doc.FileId is { } fid)
                usedFileIds.Add(fid);
        }

        var embeddedFileId = EmbeddedGeneralSettingsFileId;
        while (usedFileIds.Contains(embeddedFileId))
            embeddedFileId++;

        var rawBody = (candidate.MainDocument.RawBody ?? string.Empty).Replace("\r\n", "\n", StringComparison.Ordinal).TrimEnd('\n');
        var sb = new StringBuilder();
        sb.Append("%YAML 1.1\n");
        sb.Append("%TAG !u! tag:unity3d.com,2011:\n");
        sb.Append($"--- !u!114 &{embeddedFileId}\n");
        sb.Append(rawBody).Append('\n');
        foreach (var doc in candidate.Yaml.Documents)
        {
            if (doc == candidate.MainDocument)
                continue;

            if (!string.IsNullOrEmpty(doc.RawHeader))
                sb.Append(doc.RawHeader.Replace("\r\n", "\n", StringComparison.Ordinal).TrimEnd('\n')).Append('\n');
            if (!string.IsNullOrEmpty(doc.RawBody))
                sb.Append(doc.RawBody.Replace("\r\n", "\n", StringComparison.Ordinal).TrimEnd('\n')).Append('\n');
        }

        var formattedName = FormatYamlScalar(candidate.Name);
        sb.Append(BuildWrapperMonoBehaviourBlock(perBuildTargetScriptGuid, formattedName, $"{{fileID: {embeddedFileId}}}")).Append('\n');
        FileOps.WriteAllTextUtf8(candidate.FilePath, sb.ToString());
    }

    private static string BuildWrapperMonoBehaviourBlock(string scriptGuid, string formattedName, string valueRefYaml) =>
        $$"""
        --- !u!114 &{{MainAssetFileId}}
        MonoBehaviour:
          m_ObjectHideFlags: 0
          m_CorrespondingSourceObject: {fileID: 0}
          m_PrefabInstance: {fileID: 0}
          m_PrefabAsset: {fileID: 0}
          m_GameObject: {fileID: 0}
          m_Enabled: 1
          m_EditorHideFlags: 0
          m_Script: {fileID: 11500000, guid: {{scriptGuid}}, type: 3}
          m_Name: {{formattedName}}
          m_EditorClassIdentifier: 
          Keys: 01000000
          Values:
          - {{valueRefYaml}}
        """;

    private static string FormatYamlScalar(string value)
    {
        var needsQuoting =
            string.IsNullOrEmpty(value) ||
            char.IsWhiteSpace(value[0]) ||
            char.IsWhiteSpace(value[^1]) ||
            value[0] is '-' or '?' or ':' or ',' or '[' or ']' or '{' or '}' or '#' or '&' or '*' or '!' or '|' or '>' or '\'' or '"' or '%' or '@' or '`' ||
            value.Any(static ch => ch is ':' or '#' or '\'' or '"' or '[' or ']' or '{' or '}' or '\r' or '\n' or '\t' || char.IsControl(ch));

        return needsQuoting
            ? UnityYamlEmitter.EmitNode(new YamlScalarNode(value) { Style = ScalarStyle.DoubleQuoted })
            : value;
    }

    private string EnsureOpenXrPackageSettingsAsset(
        string projectDir,
        string openXrPackageSettingsScriptGuid,
        string openXrSettingsAssetGuid,
        bool dryRun)
    {
        var fullAssetPath = Path.Combine(projectDir, OpenXrPackageSettingsRelPath.Replace('/', Path.DirectorySeparatorChar));
        var metaPath = fullAssetPath + ".meta";
        var assetGuid = UnityMetaFileHelper.TryReadGuid(metaPath)
                        ?? UnityProjectFixesService.DeterministicGuid($"sfm-xr-asset:{OpenXrPackageSettingsRelPath}");

        if (dryRun)
            return assetGuid;

        var parentDir = Path.GetDirectoryName(fullAssetPath)!;
        Directory.CreateDirectory(parentDir);
        _fixes.EnsureFolderMetaTree(projectDir, parentDir);

        var wrapperDoc = BuildWrapperMonoBehaviourBlock(
            openXrPackageSettingsScriptGuid,
            "OpenXR Package Settings",
            $"{{fileID: {MainAssetFileId}, guid: {openXrSettingsAssetGuid}, type: 2}}");
        FileOps.WriteAllTextUtf8(fullAssetPath, $"%YAML 1.1\n%TAG !u! tag:unity3d.com,2011:\n{wrapperDoc}\n");

        if (!File.Exists(metaPath))
        {
            FileOps.WriteAllTextUtf8(metaPath, $$"""
                fileFormatVersion: 2
                guid: {{assetGuid}}
                NativeFormatImporter:
                  externalObjects: {}
                  mainObjectFileID: {{MainAssetFileId}}
                  userData: 
                  assetBundleName: 
                  assetBundleVariant: 
                """ + "\n");
        }

        return assetGuid;
    }

    private static int PatchEditorBuildSettingsConfigObjects(
        string editorBuildSettingsPath,
        IReadOnlyDictionary<string, string> desiredEntries,
        IReadOnlySet<string> existingAssetGuids,
        bool dryRun)
    {
        if (!UnityYamlFile.TryLoad(editorBuildSettingsPath, out var yaml) || yaml is null)
            return 0;

        var doc = yaml.Documents.FirstOrDefault(d => d.ClassId == 1045 || d.UnityType == "EditorBuildSettings");
        var body = doc?.Root.Children.TryGetValue(new YamlScalarNode("EditorBuildSettings"), out var bodyNode) == true
            ? bodyNode as YamlMappingNode
            : null;
        if (doc is null || body is null)
            return 0;

        var configKeyNode = new YamlScalarNode("m_configObjects");
        if (!body.Children.TryGetValue(configKeyNode, out var cfgNode) || cfgNode is not YamlMappingNode configObjects)
        {
            configObjects = new YamlMappingNode { Style = MappingStyle.Block };
            body.Add(configKeyNode, configObjects);
        }

        var added = 0;
        foreach (var (key, targetGuid) in desiredEntries.OrderBy(static kv => kv.Key, StringComparer.Ordinal))
        {
            var entryKey = new YamlScalarNode(key);
            if (configObjects.Children.TryGetValue(entryKey, out var existingNode) &&
                UnityObjectRef.TryRead(existingNode, out var existingRef) &&
                existingRef.FileId != 0 &&
                !string.IsNullOrEmpty(existingRef.Guid) &&
                existingAssetGuids.Contains(existingRef.Guid))
            {
                continue;
            }

            configObjects.Style = MappingStyle.Block;
            var refMapping = new YamlMappingNode();
            new UnityObjectRef(MainAssetFileId, targetGuid, 2).WriteTo(refMapping);
            configObjects.Children[entryKey] = refMapping;
            doc.MarkDirty();
            added++;
        }

        if (added > 0 && !dryRun)
            FileOps.WriteAllTextUtf8(editorBuildSettingsPath, yaml.ToYamlString());

        return added;
    }

    private static bool GuidEquals(string? actual, string? expected) =>
        expected is not null && string.Equals(actual, expected, StringComparison.OrdinalIgnoreCase);

    private static bool HasAllKeys(YamlMappingNode mapping, params string[] keys)
    {
        foreach (var key in keys)
        {
            if (!mapping.Children.ContainsKey(new YamlScalarNode(key)))
                return false;
        }

        return true;
    }

    private static YamlMappingNode? GetMonoBehaviourBody(UnityYamlDocument doc) =>
        doc.Root.Children.TryGetValue(new YamlScalarNode("MonoBehaviour"), out var node)
            ? node as YamlMappingNode
            : null;

    private static bool TryReadObjectRef(YamlMappingNode mapping, string key, out UnityObjectRef reference)
    {
        reference = default;
        return mapping.Children.TryGetValue(new YamlScalarNode(key), out var node) &&
               UnityObjectRef.TryRead(node, out reference);
    }

    private static string? GetScalarString(YamlMappingNode mapping, string key) =>
        mapping.Children.TryGetValue(new YamlScalarNode(key), out var node) && node is YamlScalarNode scalar
            ? scalar.Value
            : null;
}
