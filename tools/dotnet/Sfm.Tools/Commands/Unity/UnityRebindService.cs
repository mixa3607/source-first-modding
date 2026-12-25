using System.Buffers;
using JetBrains.Annotations;
using Microsoft.Extensions.Logging;
using Sfm.Common.Services;
using Sfm.Tools.Services.Unity.Project;
using Sfm.Tools.Services.Unity.Yaml;

namespace Sfm.Tools.Commands.Unity;

internal sealed record UnityRebindOptions(
    string ProjectDir,
    IReadOnlyList<string> DllMetaPaths,
    IReadOnlyList<string> DllMetaDirs,
    IReadOnlyList<string> ExcludeDlls,
    IReadOnlyList<string> SourceDirs,
    string? UnityDataDir,
    bool RemapShaders,
    IReadOnlyList<string> DummyShaderDirs,
    bool RemapComputes,
    IReadOnlyList<string> DummyComputeDirs,
    bool DryRun,
    bool RemapSprites = false);

[UsedImplicitly(ImplicitUseTargetFlags.WithMembers)]
internal sealed record UnityRebindUnresolvedSample(
    string File,
    string DllName,
    string DllGuid,
    long FileId);

[UsedImplicitly(ImplicitUseTargetFlags.WithMembers)]
internal sealed record UnityRebindResult(
    string ProjectDir,
    bool DryRun,
    int DllsTargeted,
    int ScriptsIndexed,
    int ShadersIndexed,
    int ComputesIndexed,
    int FilesScanned,
    int FilesModified,
    int ScriptsRemapped,
    int ScriptsUnresolved,
    int ShadersRemapped,
    int ComputesRemapped,
    int DummyFilesRemoved,
    Dictionary<string, int> ScriptsRemappedByDll,
    List<UnityRebindUnresolvedSample> UnresolvedSamples,
    int SpritesIndexed = 0,
    int SpritesRemapped = 0,
    int SpriteTextureMetasUpdated = 0,
    int SpritesRemoved = 0);

internal sealed class UnityRebindService(
    UnityProjectFiles projectFiles,
    UnityScriptIndexer scriptIndexer,
    UnityAssetIndexer assetIndexer,
    UnitySpriteRemapService spriteRemap,
    ILogger<UnityRebindService> logger)
{
    private readonly UnityProjectFiles _projectFiles = projectFiles;
    private readonly UnityScriptIndexer _scriptIndexer = scriptIndexer;
    private readonly UnityAssetIndexer _assetIndexer = assetIndexer;
    private readonly UnitySpriteRemapService _spriteRemap = spriteRemap;
    private readonly ILogger<UnityRebindService> _logger = logger;

    public UnityRebindResult Rebind(UnityRebindOptions options)
    {
        var (projectDir, assetsDir) = _projectFiles.ResolveProjectDirs(options.ProjectDir);

        var dummyShaderDirs = ResolveDummyDirs(options.DummyShaderDirs, options.RemapShaders, Path.Combine(assetsDir, "Shader"));
        var dummyComputeDirs = ResolveDummyDirs(options.DummyComputeDirs, options.RemapComputes, Path.Combine(assetsDir, "ComputeShader"));
        var doShaders = options.RemapShaders || dummyShaderDirs.Count > 0;
        var doComputes = options.RemapComputes || dummyComputeDirs.Count > 0;
        var doSprites = options.RemapSprites;

        // 1. Collect targeted DLL GUIDs (dllGuid -> dllName)
        var dllNameByGuid = _scriptIndexer.CollectTargetDllGuids(
            options.DllMetaPaths, options.DllMetaDirs, options.ExcludeDlls);

        if (dllNameByGuid.Count == 0 && !doShaders && !doComputes && !doSprites)
        {
            throw new InvalidDataException(
                "No rebind targets specified. Pass --dll-meta, --dll-meta-dir, --remap-shaders/--dummy-shader-dir, --remap-computes/--dummy-compute-dir, or --remap-sprites.");
        }

        // 2. Index .cs, .shader, and .compute sources across resolved source roots
        var scriptByFileId = new Dictionary<long, IndexedScript>();
        var shaderByName = new Dictionary<string, IndexedShaderTarget>(StringComparer.Ordinal);
        var computeByStem = new Dictionary<string, string>(StringComparer.Ordinal);

        if (dllNameByGuid.Count > 0 || doShaders || doComputes)
        {
            var sourceRoots = ResolveSourceRoots(projectDir, assetsDir, options);
            foreach (var root in sourceRoots)
            {
                foreach (var file in _projectFiles.EnumerateSourceAssets(root))
                {
                    var ext = Path.GetExtension(file);
                    if (ext.Equals(".cs", StringComparison.OrdinalIgnoreCase))
                    {
                        if (dllNameByGuid.Count == 0)
                            continue;
                        if (UnityMetaFileHelper.TryReadGuid(file + ".meta") is { } guid)
                            _scriptIndexer.IndexCSharpFile(file, guid, scriptByFileId);
                    }
                    else if (ext.Equals(".shader", StringComparison.OrdinalIgnoreCase) && doShaders)
                    {
                        _assetIndexer.IndexShaderFile(file, dummyShaderDirs, shaderByName);
                    }
                    else if (ext.Equals(".compute", StringComparison.OrdinalIgnoreCase) && doComputes)
                    {
                        _assetIndexer.IndexComputeFile(file, computeByStem);
                    }
                }
            }
        }

        // 3. Build dummy shader / compute GUID maps
        var shaderPlan = doShaders
            ? _assetIndexer.BuildDummyShaderGuidMap(dummyShaderDirs, shaderByName)
            : new DummyAssetRemapPlan(new Dictionary<string, string>(StringComparer.Ordinal), []);
        var shaderGuidMap = shaderPlan.GuidMap;

        var resourcesDir = Path.Combine(assetsDir, "Resources");
        var computePlan = doComputes
            ? _assetIndexer.BuildDummyComputeGuidMap(
                dummyComputeDirs,
                computeByStem,
                resourcesDir: Directory.Exists(resourcesDir) ? resourcesDir : null)
            : new DummyAssetRemapPlan(new Dictionary<string, string>(StringComparer.Ordinal), []);
        var computeGuidMap = computePlan.GuidMap;

        var spritePlan = doSprites
            ? _spriteRemap.BuildTightSpriteRemapPlan(assetsDir)
            : new SpriteRemapPlan(new Dictionary<string, string>(StringComparer.Ordinal), [], []);
        var spriteGuidMap = spritePlan.GuidMap;

        // 4. Scan and rewrite YAML assets in <project>/Assets and <project>/ProjectSettings
        var scriptsRemapped = 0;
        var scriptsUnresolved = 0;
        var shadersRemapped = 0;
        var computesRemapped = 0;
        var spritesRemapped = 0;
        var remappedByDll = new Dictionary<string, int>(StringComparer.Ordinal);
        var unresolvedSamples = new List<UnityRebindUnresolvedSample>();

        var targetGuids = new HashSet<string>(dllNameByGuid.Keys, StringComparer.Ordinal);
        targetGuids.UnionWith(shaderGuidMap.Keys);
        targetGuids.UnionWith(computeGuidMap.Keys);
        targetGuids.UnionWith(spriteGuidMap.Keys);
        var targetGuidSearch = targetGuids.Count > 0
            ? SearchValues.Create([.. targetGuids], StringComparison.Ordinal)
            : null;

        var projectSettingsDir = Path.Combine(projectDir, "ProjectSettings");
        var batchStats = targetGuidSearch is null
            ? new YamlBatchStats(0, 0)
            : _projectFiles.ProcessYamlFiles(
                [assetsDir, projectSettingsDir],
                _projectFiles.AllYamlExtensions,
                options.DryRun,
                (fullPath, yaml) =>
                {
                    var relPath = PathSafety.GetRelativeUnixPath(projectDir, fullPath);

                    foreach (var doc in yaml.Documents)
                    {
                        if (!doc.RawBodyMayContainAny(targetGuidSearch))
                            continue;

                        var docChanged = false;
                        foreach (var match in doc.FindObjectRefs())
                        {
                            if (match.Reference.Guid is not { } guid)
                                continue;

                            var fid = match.Reference.FileId;

                            if (dllNameByGuid.TryGetValue(guid, out var dllName))
                            {
                                if (scriptByFileId.TryGetValue(fid, out var script))
                                {
                                    scriptsRemapped++;
                                    remappedByDll[dllName] = remappedByDll.TryGetValue(dllName, out var c) ? c + 1 : 1;
                                    new UnityObjectRef(UnityMonoScriptId.ScriptFileId, script.Guid, 3).WriteTo(match.Node);
                                    docChanged = true;
                                }
                                else
                                {
                                    scriptsUnresolved++;
                                    if (unresolvedSamples.Count < 50)
                                        unresolvedSamples.Add(new UnityRebindUnresolvedSample(relPath, dllName, guid, fid));
                                }

                                continue;
                            }

                            if (shaderGuidMap.TryGetValue(guid, out var nextShader))
                            {
                                shadersRemapped++;
                                new UnityObjectRef(fid, nextShader, 3).WriteTo(match.Node);
                                docChanged = true;
                                continue;
                            }

                            if (computeGuidMap.TryGetValue(guid, out var nextCompute))
                            {
                                computesRemapped++;
                                new UnityObjectRef(fid, nextCompute, 3).WriteTo(match.Node);
                                docChanged = true;
                                continue;
                            }

                            if (fid == UnitySpriteRemapService.NativeSpriteFileId &&
                                spriteGuidMap.TryGetValue(guid, out var nextSpriteTex))
                            {
                                spritesRemapped++;
                                new UnityObjectRef(UnitySpriteRemapService.NativeSpriteFileId, nextSpriteTex, 3).WriteTo(match.Node);
                                docChanged = true;
                            }
                        }

                        if (docChanged)
                            doc.MarkDirty();
                    }
                });

        var filesScanned = batchStats.FilesScanned;
        var filesModified = batchStats.FilesModified;

        // 5. Update native sprite TextureImporter .meta files first (fail-fast before removing standalone sprites),
        // then delete remapped dummy shaders/computes and remapped standalone sprite .asset files (+ .meta).
        var spriteMetasUpdated = spritePlan.TextureMetaUpdates.Count > 0
            ? _spriteRemap.ApplyTextureMetaUpdates(spritePlan.TextureMetaUpdates, options.DryRun)
            : 0;

        var dummyFilesToRemove = new List<string>(shaderPlan.RemappedFiles.Count + computePlan.RemappedFiles.Count);
        dummyFilesToRemove.AddRange(shaderPlan.RemappedFiles);
        dummyFilesToRemove.AddRange(computePlan.RemappedFiles);

        if (!options.DryRun)
        {
            foreach (var remappedFile in dummyFilesToRemove.Concat(spritePlan.RemappedFiles))
            {
                DeleteIfExists(remappedFile);
                DeleteIfExists(remappedFile + ".meta");
            }
        }

        _logger.LogInformation(
            "Unity rebind ({Mode}) on '{Project}': dlls={Dlls}, scriptsIndexed={Indexed}, scanned={Scanned}, modified={Modified}, scriptsRemapped={Remapped}, scriptsUnresolved={Unresolved}, shadersRemapped={Shaders}, computesRemapped={Computes}, spritesRemapped={Sprites}, spriteMetasUpdated={SpriteMetas}, spritesRemoved={SpritesRemoved}, dummyFilesRemoved={Removed}",
            options.DryRun ? "dry-run" : "apply",
            projectDir,
            dllNameByGuid.Count,
            scriptByFileId.Count,
            filesScanned,
            filesModified,
            scriptsRemapped,
            scriptsUnresolved,
            shadersRemapped,
            computesRemapped,
            spritesRemapped,
            spriteMetasUpdated,
            spritePlan.RemappedFiles.Count,
            dummyFilesToRemove.Count);

        if (scriptsUnresolved > 0)
        {
            _logger.LogWarning(
                "Unity rebind left {Count} unresolved DLL script reference(s); first sample: {Sample}",
                scriptsUnresolved,
                unresolvedSamples.Count > 0 ? unresolvedSamples[0] : null);
        }

        return new UnityRebindResult(
            ProjectDir: projectDir,
            DryRun: options.DryRun,
            DllsTargeted: dllNameByGuid.Count,
            ScriptsIndexed: scriptByFileId.Count,
            ShadersIndexed: shaderGuidMap.Count,
            ComputesIndexed: computeGuidMap.Count,
            FilesScanned: filesScanned,
            FilesModified: filesModified,
            ScriptsRemapped: scriptsRemapped,
            ScriptsUnresolved: scriptsUnresolved,
            ShadersRemapped: shadersRemapped,
            ComputesRemapped: computesRemapped,
            DummyFilesRemoved: dummyFilesToRemove.Count,
            ScriptsRemappedByDll: remappedByDll
                .OrderBy(kv => kv.Key, StringComparer.Ordinal)
                .ToDictionary(kv => kv.Key, kv => kv.Value, StringComparer.Ordinal),
            UnresolvedSamples: unresolvedSamples,
            SpritesIndexed: spriteGuidMap.Count,
            SpritesRemapped: spritesRemapped,
            SpriteTextureMetasUpdated: spriteMetasUpdated,
            SpritesRemoved: spritePlan.RemappedFiles.Count);
    }

    private static List<string> ResolveSourceRoots(string projectDir, string assetsDir, UnityRebindOptions options)
    {
        var roots = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);

        void AddIfExists(string dir)
        {
            var full = Path.GetFullPath(dir);
            if (Directory.Exists(full) && seen.Add(full))
                roots.Add(full);
        }

        if (options.SourceDirs.Count > 0)
        {
            foreach (var dir in options.SourceDirs)
            {
                var full = Path.GetFullPath(dir);
                if (!Directory.Exists(full))
                    throw new DirectoryNotFoundException($"Source directory not found: '{full}'.");
                if (seen.Add(full))
                    roots.Add(full);
            }

            if (!string.IsNullOrWhiteSpace(options.UnityDataDir))
            {
                var builtIn = Path.Combine(
                    Path.GetFullPath(options.UnityDataDir), "Resources", "PackageManager", "BuiltInPackages");
                AddIfExists(builtIn);
            }
        }
        else
        {
            AddIfExists(Path.Combine(projectDir, "Packages"));
            AddIfExists(Path.Combine(projectDir, "Library", "PackageCache"));
            if (!string.IsNullOrWhiteSpace(options.UnityDataDir))
            {
                var builtIn = Path.Combine(
                    Path.GetFullPath(options.UnityDataDir), "Resources", "PackageManager", "BuiltInPackages");
                AddIfExists(builtIn);
            }

            AddIfExists(assetsDir);
        }

        return roots;
    }

    private static IReadOnlyList<string> ResolveDummyDirs(
        IReadOnlyList<string> explicitDirs,
        bool remapFlag,
        string defaultDir) =>
        explicitDirs.Count > 0
            ? explicitDirs
            : remapFlag && Directory.Exists(defaultDir)
                ? [defaultDir]
                : [];

    private static void DeleteIfExists(string path)
    {
        if (File.Exists(path))
            File.Delete(path);
    }
}
