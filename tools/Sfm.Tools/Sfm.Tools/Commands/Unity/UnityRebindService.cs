using JetBrains.Annotations;
using Microsoft.Extensions.Logging;
using Sfm.Tools.Services;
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
    bool DedupDummyShaders,
    bool DryRun);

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
    int DummyShadersDeduplicated,
    Dictionary<string, int> ScriptsRemappedByDll,
    List<UnityRebindUnresolvedSample> UnresolvedSamples);

internal sealed class UnityRebindService(
    IUnityProjectFiles projectFiles,
    IUnityScriptIndexer scriptIndexer,
    IUnityAssetIndexer assetIndexer,
    ILogger<UnityRebindService> logger)
{
    private readonly IUnityProjectFiles _projectFiles = projectFiles;
    private readonly IUnityScriptIndexer _scriptIndexer = scriptIndexer;
    private readonly IUnityAssetIndexer _assetIndexer = assetIndexer;
    private readonly ILogger<UnityRebindService> _logger = logger;

    public UnityRebindResult Rebind(UnityRebindOptions options)
    {
        var projectDir = Path.GetFullPath(options.ProjectDir);
        var assetsDir = Path.Combine(projectDir, "Assets");
        if (!Directory.Exists(assetsDir))
            throw new DirectoryNotFoundException($"Unity project Assets directory not found: '{assetsDir}'.");

        var doShaders = options.RemapShaders || options.DummyShaderDirs.Count > 0;
        var doComputes = options.RemapComputes || options.DummyComputeDirs.Count > 0;
        var doDedup = options.DedupDummyShaders;

        // 1. Collect targeted DLL GUIDs (dllGuid -> dllName)
        var dllNameByGuid = _scriptIndexer.CollectTargetDllGuids(
            options.DllMetaPaths, options.DllMetaDirs, options.ExcludeDlls);

        if (dllNameByGuid.Count == 0 && !doShaders && !doComputes && !doDedup)
        {
            throw new InvalidDataException(
                "No rebind targets specified. Pass --dll-meta, --dll-meta-dir, --remap-shaders/--dummy-shader-dir, --remap-computes/--dummy-compute-dir, or --dedup-dummy-shaders.");
        }

        // 2. Index .cs, .shader, and .compute sources across resolved source roots
        var scriptByFileId = new Dictionary<long, IndexedScript>();
        var shaderByName = new Dictionary<string, string>(StringComparer.Ordinal);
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
                        _assetIndexer.IndexShaderFile(file, options.DummyShaderDirs, shaderByName);
                    }
                    else if (ext.Equals(".compute", StringComparison.OrdinalIgnoreCase) && doComputes)
                    {
                        _assetIndexer.IndexComputeFile(file, computeByStem);
                    }
                }
            }
        }

        // 3. Build dummy shader / compute GUID maps and optional dummy shader dedup plan
        var shaderGuidMap = doShaders
            ? _assetIndexer.BuildDummyShaderGuidMap(options.DummyShaderDirs, shaderByName)
            : new Dictionary<string, string>(StringComparer.Ordinal);

        var computeGuidMap = doComputes
            ? _assetIndexer.BuildDummyComputeGuidMap(options.DummyComputeDirs, computeByStem)
            : new Dictionary<string, string>(StringComparer.Ordinal);

        var dedupPlan = doDedup
            ? _assetIndexer.BuildDummyShaderDedupPlan(projectDir, assetsDir)
            : new DummyShaderDedupPlan(new Dictionary<string, string>(StringComparer.Ordinal), []);

        foreach (var (dupGuid, canonicalGuid) in dedupPlan.GuidRemaps)
        {
            // Resolve transitive remap if the canonical dummy shader is also being remapped to a real shader.
            var targetGuid = shaderGuidMap.TryGetValue(canonicalGuid, out var realGuid) ? realGuid : canonicalGuid;
            if (!string.Equals(dupGuid, targetGuid, StringComparison.Ordinal))
                shaderGuidMap.TryAdd(dupGuid, targetGuid);
        }

        // 4. Scan and rewrite YAML assets in <project>/Assets and <project>/ProjectSettings
        var filesScanned = 0;
        var filesModified = 0;
        var scriptsRemapped = 0;
        var scriptsUnresolved = 0;
        var shadersRemapped = 0;
        var computesRemapped = 0;
        var remappedByDll = new Dictionary<string, int>(StringComparer.Ordinal);
        var unresolvedSamples = new List<UnityRebindUnresolvedSample>();

        var yamlFiles = _projectFiles.EnumerateYamlFiles(assetsDir, _projectFiles.AllYamlExtensions);
        var projectSettingsDir = Path.Combine(projectDir, "ProjectSettings");
        if (Directory.Exists(projectSettingsDir))
        {
            yamlFiles.AddRange(_projectFiles.EnumerateYamlFiles(projectSettingsDir, _projectFiles.AllYamlExtensions));
        }

        foreach (var fullPath in yamlFiles)
        {
            if (_projectFiles.IsSkippableNonScriptAsset(fullPath))
                continue;

            if (!UnityYamlFile.TryLoad(fullPath, out var yaml) || yaml is null)
                continue;

            filesScanned++;
            var relPath = PathSafety.NormalizeRelativePath(Path.GetRelativePath(projectDir, fullPath));

            foreach (var doc in yaml.Documents)
            {
                if (doc.RawBody is null || !doc.RawBody.Contains("guid:", StringComparison.Ordinal))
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
                    }
                }

                if (docChanged)
                    doc.MarkDirty();
            }

            if (!yaml.IsModified)
                continue;

            filesModified++;
            if (!options.DryRun)
                _projectFiles.WriteFileSafely(projectDir, fullPath, yaml.ToYamlString());
        }

        // 5. Delete duplicate dummy .shader and .shader.meta files when applying
        if (!options.DryRun)
        {
            foreach (var dupShader in dedupPlan.DuplicateShaderFiles)
            {
                _projectFiles.DeleteFileSafely(projectDir, dupShader);
                _projectFiles.DeleteFileSafely(projectDir, dupShader + ".meta");
            }
        }

        _logger.LogInformation(
            "Unity rebind ({Mode}) on '{Project}': dlls={Dlls}, scriptsIndexed={Indexed}, scanned={Scanned}, modified={Modified}, scriptsRemapped={Remapped}, scriptsUnresolved={Unresolved}, shadersRemapped={Shaders}, computesRemapped={Computes}, dummyShadersDeduped={Deduped}",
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
            dedupPlan.DuplicateShaderFiles.Count);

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
            DummyShadersDeduplicated: dedupPlan.DuplicateShaderFiles.Count,
            ScriptsRemappedByDll: remappedByDll
                .OrderBy(kv => kv.Key, StringComparer.Ordinal)
                .ToDictionary(kv => kv.Key, kv => kv.Value, StringComparer.Ordinal),
            UnresolvedSamples: unresolvedSamples);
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
        }
        else
        {
            AddIfExists(assetsDir);
            AddIfExists(Path.Combine(projectDir, "Library", "PackageCache"));
        }

        if (!string.IsNullOrWhiteSpace(options.UnityDataDir))
        {
            var builtIn = Path.Combine(
                Path.GetFullPath(options.UnityDataDir), "Resources", "PackageManager", "BuiltInPackages");
            AddIfExists(builtIn);
        }

        return roots;
    }
}
