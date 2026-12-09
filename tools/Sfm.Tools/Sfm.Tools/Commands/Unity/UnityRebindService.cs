using System.Text;
using System.Text.RegularExpressions;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.Extensions.Logging;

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
    bool FailOnUnresolved);

internal sealed record UnityRebindUnresolvedSample(
    string File,
    string DllName,
    string DllGuid,
    long FileId);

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
    Dictionary<string, int> ScriptsRemappedByDll,
    List<UnityRebindUnresolvedSample> UnresolvedSamples);

internal sealed partial class UnityRebindService(ILogger<UnityRebindService> logger)
{
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    private static readonly HashSet<string> YamlExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".unity", ".prefab", ".asset", ".controller", ".mat", ".anim", ".overrideController",
    };

    [GeneratedRegex(@"^\s*Shader\s+""([^""]+)""", RegexOptions.Multiline)]
    private static partial Regex ShaderNameRegex();

    [GeneratedRegex(@"\{fileID:\s*(-?\d+),\s*guid:\s*([0-9a-f]{32}),\s*type:\s*(\d+)\}")]
    private static partial Regex YamlRefRegex();

    private sealed record IndexedScript(string Guid, string FilePath, bool StemMatchesType);

    private readonly ILogger<UnityRebindService> _logger = logger;

    public UnityRebindResult Rebind(UnityRebindOptions options)
    {
        var projectDir = Path.GetFullPath(options.ProjectDir);
        var assetsDir = Path.Combine(projectDir, "Assets");
        if (!Directory.Exists(assetsDir))
            throw new DirectoryNotFoundException($"Unity project Assets directory not found: '{assetsDir}'.");

        var doShaders = options.RemapShaders || options.DummyShaderDirs.Count > 0;
        var doComputes = options.RemapComputes || options.DummyComputeDirs.Count > 0;

        // 1. Collect targeted DLL GUIDs (dllGuid -> dllName)
        var dllNameByGuid = CollectTargetDllGuids(options);

        if (dllNameByGuid.Count == 0 && !doShaders && !doComputes)
        {
            throw new InvalidDataException(
                "No rebind targets specified. Pass --dll-meta, --dll-meta-dir, --remap-shaders/--dummy-shader-dir, or --remap-computes/--dummy-compute-dir.");
        }

        // 2. Build source roots to index (.cs, .shader, .compute)
        var sourceRoots = ResolveSourceRoots(projectDir, assetsDir, options);
        var excludedShaderDirs = options.DummyShaderDirs.Select(NormalizeDirPrefix).ToList();

        var scriptByFileId = new Dictionary<long, IndexedScript>();
        var shaderByName = new Dictionary<string, string>(StringComparer.Ordinal);
        var computeByStem = new Dictionary<string, string>(StringComparer.Ordinal);

        foreach (var root in sourceRoots)
        {
            foreach (var file in EnumerateIndexableFiles(root))
            {
                var ext = Path.GetExtension(file);
                if (ext.Equals(".cs", StringComparison.OrdinalIgnoreCase))
                {
                    if (dllNameByGuid.Count == 0)
                        continue;

                    var guid = UnityPackageTools.TryReadMetaGuid(file + ".meta");
                    if (guid is null)
                        continue;

                    IndexCSharpFile(file, guid, scriptByFileId);
                }
                else if (ext.Equals(".shader", StringComparison.OrdinalIgnoreCase))
                {
                    if (!doShaders)
                        continue;
                    if (IsInsideAnyDir(file, excludedShaderDirs))
                        continue;

                    var guid = UnityPackageTools.TryReadMetaGuid(file + ".meta");
                    if (guid is null)
                        continue;

                    var m = ShaderNameRegex().Match(File.ReadAllText(file));
                    if (m.Success)
                        shaderByName.TryAdd(m.Groups[1].Value, guid);
                }
                else if (ext.Equals(".compute", StringComparison.OrdinalIgnoreCase))
                {
                    if (!doComputes)
                        continue;

                    var guid = UnityPackageTools.TryReadMetaGuid(file + ".meta");
                    if (guid is null)
                        continue;

                    var stem = Path.GetFileNameWithoutExtension(file);
                    computeByStem.TryAdd(stem, guid);
                }
            }
        }

        // 3. Build dummy shader / compute GUID maps
        var shaderGuidMap = new Dictionary<string, string>(StringComparer.Ordinal);
        if (doShaders)
        {
            foreach (var rawDir in options.DummyShaderDirs)
            {
                var dir = Path.GetFullPath(rawDir);
                if (!Directory.Exists(dir))
                    throw new DirectoryNotFoundException($"Dummy shader directory not found: '{dir}'.");

                foreach (var shaderFile in Directory.EnumerateFiles(dir, "*.shader", SearchOption.AllDirectories))
                {
                    var m = ShaderNameRegex().Match(File.ReadAllText(shaderFile));
                    if (!m.Success)
                        continue;

                    if (!shaderByName.TryGetValue(m.Groups[1].Value, out var realGuid))
                        continue;

                    if (UnityPackageTools.TryReadMetaGuid(shaderFile + ".meta") is { } oldGuid &&
                        !string.Equals(oldGuid, realGuid, StringComparison.Ordinal))
                    {
                        shaderGuidMap[oldGuid] = realGuid;
                    }
                }
            }
        }

        var computeGuidMap = new Dictionary<string, string>(StringComparer.Ordinal);
        if (doComputes)
        {
            foreach (var rawDir in options.DummyComputeDirs)
            {
                var dir = Path.GetFullPath(rawDir);
                if (!Directory.Exists(dir))
                    throw new DirectoryNotFoundException($"Dummy compute directory not found: '{dir}'.");

                foreach (var assetFile in Directory.EnumerateFiles(dir, "*.asset", SearchOption.AllDirectories))
                {
                    var stem = Path.GetFileNameWithoutExtension(assetFile);
                    if (!computeByStem.TryGetValue(stem, out var realGuid))
                        continue;

                    if (UnityPackageTools.TryReadMetaGuid(assetFile + ".meta") is { } oldGuid &&
                        !string.Equals(oldGuid, realGuid, StringComparison.Ordinal))
                    {
                        computeGuidMap[oldGuid] = realGuid;
                    }
                }
            }
        }

        // 4. Scan and rewrite YAML assets in <project>/Assets
        var filesScanned = 0;
        var filesModified = 0;
        var scriptsRemapped = 0;
        var scriptsUnresolved = 0;
        var shadersRemapped = 0;
        var computesRemapped = 0;
        var remappedByDll = new Dictionary<string, int>(StringComparer.Ordinal);
        var unresolvedSamples = new List<UnityRebindUnresolvedSample>();

        foreach (var fullPath in EnumerateYamlFiles(assetsDir))
        {
            if (IsSkippableNonScriptAsset(fullPath))
                continue;

            filesScanned++;
            var relPath = UnityProjectPaths.NormalizeRelativePath(Path.GetRelativePath(projectDir, fullPath));
            var original = File.ReadAllText(fullPath, Encoding.UTF8);
            var changed = false;

            var updated = YamlRefRegex().Replace(original, match =>
            {
                var fidStr = match.Groups[1].Value;
                var guid = match.Groups[2].Value;

                if (dllNameByGuid.TryGetValue(guid, out var dllName))
                {
                    if (long.TryParse(fidStr, out var fid) && scriptByFileId.TryGetValue(fid, out var script))
                    {
                        scriptsRemapped++;
                        remappedByDll[dllName] = remappedByDll.TryGetValue(dllName, out var c) ? c + 1 : 1;
                        changed = true;
                        return $"{{fileID: 11500000, guid: {script.Guid}, type: 3}}";
                    }

                    scriptsUnresolved++;
                    if (unresolvedSamples.Count < 50 && long.TryParse(fidStr, out var unresolvedFid))
                    {
                        unresolvedSamples.Add(new UnityRebindUnresolvedSample(relPath, dllName, guid, unresolvedFid));
                    }

                    return match.Value;
                }

                if (shaderGuidMap.TryGetValue(guid, out var nextShader))
                {
                    shadersRemapped++;
                    changed = true;
                    return $"{{fileID: {fidStr}, guid: {nextShader}, type: 3}}";
                }

                if (computeGuidMap.TryGetValue(guid, out var nextCompute))
                {
                    computesRemapped++;
                    changed = true;
                    return $"{{fileID: {fidStr}, guid: {nextCompute}, type: 3}}";
                }

                return match.Value;
            });

            if (!changed)
                continue;

            filesModified++;
            if (!options.DryRun)
            {
                UnityProjectPaths.ResolveWithin(projectDir, relPath);
                UnityProjectPaths.EnsureNoSymlinksInAncestors(projectDir, fullPath);
                File.WriteAllText(fullPath, updated, Utf8NoBom);
            }
        }

        _logger.LogInformation(
            "Unity rebind ({Mode}) on '{Project}': dlls={Dlls}, scriptsIndexed={Indexed}, scanned={Scanned}, modified={Modified}, scriptsRemapped={Remapped}, scriptsUnresolved={Unresolved}, shadersRemapped={Shaders}, computesRemapped={Computes}",
            options.DryRun ? "dry-run" : "apply",
            projectDir,
            dllNameByGuid.Count,
            scriptByFileId.Count,
            filesScanned,
            filesModified,
            scriptsRemapped,
            scriptsUnresolved,
            shadersRemapped,
            computesRemapped);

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
            ScriptsRemappedByDll: remappedByDll
                .OrderBy(kv => kv.Key, StringComparer.Ordinal)
                .ToDictionary(kv => kv.Key, kv => kv.Value, StringComparer.Ordinal),
            UnresolvedSamples: unresolvedSamples);
    }

    private Dictionary<string, string> CollectTargetDllGuids(UnityRebindOptions options)
    {
        var excluded = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var raw in options.ExcludeDlls)
        {
            var trimmed = raw.Trim();
            if (string.IsNullOrEmpty(trimmed))
                continue;
            excluded.Add(trimmed.EndsWith(".dll", StringComparison.OrdinalIgnoreCase) ? trimmed : trimmed + ".dll");
        }

        var dllNameByGuid = new Dictionary<string, string>(StringComparer.Ordinal);

        void AddMetaFile(string metaPath)
        {
            var fullMeta = Path.GetFullPath(metaPath);
            if (!File.Exists(fullMeta))
                throw new FileNotFoundException($"DLL .meta file not found: '{fullMeta}'.", fullMeta);

            var fileName = Path.GetFileName(fullMeta);
            var dllName = fileName.EndsWith(".meta", StringComparison.OrdinalIgnoreCase)
                ? fileName[..^".meta".Length]
                : fileName;

            if (excluded.Contains(dllName))
                return;

            var guid = UnityPackageTools.TryReadMetaGuid(fullMeta)
                       ?? throw new InvalidDataException($"Could not read 'guid:' from '{fullMeta}'.");

            dllNameByGuid[guid] = dllName;
        }

        foreach (var meta in options.DllMetaPaths)
            AddMetaFile(meta);

        foreach (var rawDir in options.DllMetaDirs)
        {
            var fullDir = Path.GetFullPath(rawDir);
            if (!Directory.Exists(fullDir))
                throw new DirectoryNotFoundException($"DLL .meta directory not found: '{fullDir}'.");

            foreach (var meta in Directory.EnumerateFiles(fullDir, "*.dll.meta", SearchOption.AllDirectories)
                         .OrderBy(p => p, StringComparer.Ordinal))
            {
                AddMetaFile(meta);
            }
        }

        return dllNameByGuid;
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
            var builtIn = Path.Combine(Path.GetFullPath(options.UnityDataDir), "Resources", "PackageManager", "BuiltInPackages");
            AddIfExists(builtIn);
        }

        return roots;
    }

    private void IndexCSharpFile(string filePath, string guid, Dictionary<long, IndexedScript> scriptByFileId)
    {
        var stem = Path.GetFileNameWithoutExtension(filePath);
        var src = File.ReadAllText(filePath, Encoding.UTF8);
        var tree = CSharpSyntaxTree.ParseText(src, CSharpParseOptions.Default.WithLanguageVersion(LanguageVersion.Preview));
        var root = tree.GetRoot();

        foreach (var typeDecl in root.DescendantNodes().OfType<ClassDeclarationSyntax>())
        {
            // Unity MonoScript assets only bind top-level classes (not nested types).
            if (typeDecl.Parent is not (CompilationUnitSyntax or BaseNamespaceDeclarationSyntax))
                continue;

            var ns = GetNamespace(typeDecl);
            var typeName = typeDecl.Identifier.ValueText;
            var fid = UnityPackageTools.ComputeUnityDllFileId(ns, typeName);
            var stemMatches = string.Equals(stem, typeName, StringComparison.Ordinal);
            var candidate = new IndexedScript(guid, filePath, stemMatches);

            if (!scriptByFileId.TryGetValue(fid, out var existing))
            {
                scriptByFileId[fid] = candidate;
            }
            else if (candidate.StemMatchesType && !existing.StemMatchesType)
            {
                scriptByFileId[fid] = candidate;
            }
            else if (!string.Equals(existing.Guid, candidate.Guid, StringComparison.Ordinal) &&
                     candidate.StemMatchesType == existing.StemMatchesType)
            {
                _logger.LogDebug(
                    "Duplicate MonoScript fileID {FileId} for '{Ns}.{Type}': keeping '{Existing}' over '{Candidate}'",
                    fid, ns, typeName, existing.FilePath, candidate.FilePath);
            }
        }
    }

    private static string GetNamespace(ClassDeclarationSyntax typeDecl)
    {
        var parts = new Stack<string>();
        var current = typeDecl.Parent;
        while (current is not null)
        {
            if (current is BaseNamespaceDeclarationSyntax nsDecl)
                parts.Push(nsDecl.Name.ToString());
            current = current.Parent;
        }

        return parts.Count == 0 ? "" : string.Join('.', parts);
    }

    private static IEnumerable<string> EnumerateIndexableFiles(string rootDir)
    {
        var stack = new Stack<string>();
        stack.Push(rootDir);

        while (stack.Count > 0)
        {
            var current = stack.Pop();
            foreach (var subDir in Directory.EnumerateDirectories(current).OrderBy(d => d, StringComparer.Ordinal))
            {
                var name = Path.GetFileName(subDir);
                if (name.StartsWith('.') ||
                    name.Equals("bin", StringComparison.OrdinalIgnoreCase) ||
                    name.Equals("obj", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                stack.Push(subDir);
            }

            foreach (var file in Directory.EnumerateFiles(current).OrderBy(f => f, StringComparer.Ordinal))
            {
                var ext = Path.GetExtension(file);
                if (ext.Equals(".cs", StringComparison.OrdinalIgnoreCase) ||
                    ext.Equals(".shader", StringComparison.OrdinalIgnoreCase) ||
                    ext.Equals(".compute", StringComparison.OrdinalIgnoreCase))
                {
                    yield return file;
                }
            }
        }
    }

    private static IEnumerable<string> EnumerateYamlFiles(string assetsDir)
    {
        var files = new List<string>();
        var stack = new Stack<string>();
        stack.Push(assetsDir);

        while (stack.Count > 0)
        {
            var current = stack.Pop();
            foreach (var subDir in Directory.EnumerateDirectories(current))
            {
                var name = Path.GetFileName(subDir);
                if (name.StartsWith('.'))
                    continue;
                stack.Push(subDir);
            }

            foreach (var file in Directory.EnumerateFiles(current))
            {
                if (YamlExtensions.Contains(Path.GetExtension(file)))
                    files.Add(file);
            }
        }

        files.Sort(StringComparer.Ordinal);
        return files;
    }

    // Skip binary .asset blobs and heavy pure-geometry/baked Unity YAML assets (Mesh, TerrainData, NavMeshData, OcclusionCullingData, LightProbes, LightingDataAsset)
    private static bool IsSkippableNonScriptAsset(string fullPath)
    {
        if (!Path.GetExtension(fullPath).Equals(".asset", StringComparison.OrdinalIgnoreCase))
            return false;

        Span<byte> buf = stackalloc byte[256];
        int read;
        using (var fs = File.OpenRead(fullPath))
            read = fs.Read(buf);

        if (read < 5)
            return true;

        var header = Encoding.ASCII.GetString(buf[..read]);
        if (!header.StartsWith("%YAML", StringComparison.Ordinal))
            return true;

        return header.Contains("--- !u!43 ", StringComparison.Ordinal) ||
               header.Contains("--- !u!156 ", StringComparison.Ordinal) ||
               header.Contains("--- !u!238 ", StringComparison.Ordinal) ||
               header.Contains("--- !u!258 ", StringComparison.Ordinal) ||
               header.Contains("--- !u!363 ", StringComparison.Ordinal) ||
               header.Contains("--- !u!1120 ", StringComparison.Ordinal);
    }

    private static string NormalizeDirPrefix(string dir)
    {
        var full = Path.GetFullPath(dir);
        return full.EndsWith(Path.DirectorySeparatorChar) ? full : full + Path.DirectorySeparatorChar;
    }

    private static bool IsInsideAnyDir(string filePath, List<string> dirPrefixes)
    {
        if (dirPrefixes.Count == 0)
            return false;
        var full = Path.GetFullPath(filePath);
        foreach (var prefix in dirPrefixes)
        {
            if (full.StartsWith(prefix, StringComparison.Ordinal))
                return true;
        }

        return false;
    }
}
