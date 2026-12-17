using System.Text.Json;
using System.Text.Json.Nodes;
using JetBrains.Annotations;
using Sfm.Tools.Services.Config;

namespace Sfm.Tools.Services.Unity.Bootstrap;

public enum UnityBootstrapPhase
{
    All,
    Prepare,
    ResolvePackages,
    Rebind,
    VerifyCompile,
}

[UsedImplicitly(ImplicitUseTargetFlags.WithMembers)]
public sealed class LocalAssemblySpec
{
    public string Name { get; set; } = "";
    public string? SourceDir { get; set; }
    public string DestDir { get; set; } = "";
    public string? StubDll { get; set; }
    public List<string> References { get; set; } = [];
    public bool AllowUnsafeCode { get; set; }
    public bool AutoReferenced { get; set; } = true;
    public bool AllowUnresolved { get; set; }
}

[UsedImplicitly(ImplicitUseTargetFlags.WithMembers)]
public sealed class RebindPluginSpec
{
    public string Dll { get; set; } = "";
    public bool AllowUnresolved { get; set; }
}

[UsedImplicitly(ImplicitUseTargetFlags.WithMembers)]
public sealed class ExternalPluginSpec
{
    public string Source { get; set; } = "";
    public string Dest { get; set; } = "";
    public bool PreserveMeta { get; set; } = true;
}

[UsedImplicitly(ImplicitUseTargetFlags.WithMembers)]
public sealed class UnpackPackageResourceSpec
{
    public string PackagePrefix { get; set; } = "";
    public string UnitypackageGlob { get; set; } = "";
    public string IncludePrefix { get; set; } = "";
}

[UsedImplicitly(ImplicitUseTargetFlags.WithMembers)]
public sealed class UnityBootstrapSectionConfig
{
    public string? TargetDir { get; set; }
    public string TemplateDir { get; set; } = "unity-project/template";
    public string? PrimaryAssembly { get; set; } = "Assembly-CSharp";
    public string PrimaryAssemblyDest { get; set; } = "Assets/Scripts/Assembly-CSharp";
    public List<string> ExcludeFiles { get; set; } = ["Cpp2ILInjected/**", "*.csproj", "bin/**", "obj/**"];
    public List<string> ExcludeAssets { get; set; } = ["StreamingAssets/aa", "StreamingAssets/aa.meta"];
    public Dictionary<string, string> Packages { get; set; } = new(StringComparer.Ordinal);
    public List<LocalAssemblySpec> LocalAssemblies { get; set; } = [];
    public List<ExternalPluginSpec> ExternalPlugins { get; set; } = [];
    public List<RebindPluginSpec> RebindPlugins { get; set; } = [];
    public List<string> RemovePlugins { get; set; } = [];
    public List<UnpackPackageResourceSpec> UnpackPackageResources { get; set; } = [];
    public bool RemapShaders { get; set; } = true;
    public List<string> DummyShaderDirs { get; set; } = ["Assets/Shader"];
    public bool DedupDummyShaders { get; set; }
    public bool RemapComputes { get; set; }
    public List<string> DummyComputeDirs { get; set; } = [];
    public bool FixSerializeRefV1 { get; set; }
    public int? UrpMaterialVersion { get; set; }
    public string Phase { get; set; } = "all";
    public bool DryRun { get; set; }
}

[UsedImplicitly(ImplicitUseTargetFlags.WithMembers)]
internal sealed class BootstrapGameSection
{
    public string Name { get; set; } = "";
    public string Version { get; set; } = "";
    public string UnityVersion { get; set; } = "";
}

[UsedImplicitly(ImplicitUseTargetFlags.WithMembers)]
internal sealed class BootstrapDatasetsSection
{
    public string ExportedProjectDir { get; set; } = "";
    public string LoweredRoot { get; set; } = "";
}

[UsedImplicitly(ImplicitUseTargetFlags.WithMembers)]
internal sealed class BootstrapUnityProjectSection
{
    public string? LocalDir { get; set; }
    public string? UnityExe { get; set; }
}

public sealed record ResolvedUnityBootstrapConfig(
    string RepoRoot,
    string UnityVersion,
    string TargetDir,
    string ExportedProjectDir,
    string LoweredRoot,
    string TemplateDir,
    string? PrimaryAssembly,
    string PrimaryAssemblyDest,
    IReadOnlyList<string> ExcludeFiles,
    IReadOnlyList<string> ExcludeAssets,
    IReadOnlyDictionary<string, string> Packages,
    IReadOnlyList<LocalAssemblySpec> LocalAssemblies,
    IReadOnlyList<ExternalPluginSpec> ExternalPlugins,
    IReadOnlyList<RebindPluginSpec> RebindPlugins,
    IReadOnlyList<string> RemovePlugins,
    IReadOnlyList<UnpackPackageResourceSpec> UnpackPackageResources,
    bool RemapShaders,
    IReadOnlyList<string> DummyShaderDirs,
    bool DedupDummyShaders,
    bool RemapComputes,
    IReadOnlyList<string> DummyComputeDirs,
    bool FixSerializeRefV1,
    int? UrpMaterialVersion,
    string? UnityExe,
    UnityBootstrapPhase Phase,
    bool DryRun);

public interface IUnityBootstrapConfigLoader
{
    ResolvedUnityBootstrapConfig Load(
        string? repoRootOrStartPath,
        IReadOnlyList<string> extraConfigFiles,
        string? phaseOverride,
        bool? dryRunOverride,
        string? targetDirOverride);
}

public sealed class UnityBootstrapConfigLoader(IRepoConfigService configService) : IUnityBootstrapConfigLoader
{
    private static readonly JsonSerializerOptions BindOptions = new()
    {
        PropertyNameCaseInsensitive = true,
    };

    private static readonly string[][] PathAnchors =
    [
        ["datasets", "exportedProjectDir"],
        ["datasets", "loweredRoot"],
        ["unityProject", "localDir"],
        ["unityProjectBootstrap", "targetDir"],
        ["unityProjectBootstrap", "templateDir"],
        ["unityProjectBootstrap", "externalPlugins", "*", "source"],
        ["unityProjectBootstrap", "localAssemblies", "*", "sourceDir"],
    ];

    private readonly IRepoConfigService _configService = configService;

    public static UnityBootstrapPhase ParsePhase(string raw) =>
        raw.Trim().ToLowerInvariant() switch
        {
            "all" => UnityBootstrapPhase.All,
            "prepare" => UnityBootstrapPhase.Prepare,
            "resolve-packages" => UnityBootstrapPhase.ResolvePackages,
            "rebind" => UnityBootstrapPhase.Rebind,
            "verify-compile" => UnityBootstrapPhase.VerifyCompile,
            _ => throw new ConfigUsageException(
                $"Invalid bootstrap phase '{raw}'. Expected one of: all, prepare, resolve-packages, rebind, verify-compile."),
        };

    public static string FormatPhase(UnityBootstrapPhase phase) =>
        phase switch
        {
            UnityBootstrapPhase.All => "all",
            UnityBootstrapPhase.Prepare => "prepare",
            UnityBootstrapPhase.ResolvePackages => "resolve-packages",
            UnityBootstrapPhase.Rebind => "rebind",
            UnityBootstrapPhase.VerifyCompile => "verify-compile",
            _ => throw new ArgumentOutOfRangeException(nameof(phase), phase, null),
        };

    public ResolvedUnityBootstrapConfig Load(
        string? repoRootOrStartPath,
        IReadOnlyList<string> extraConfigFiles,
        string? phaseOverride,
        bool? dryRunOverride,
        string? targetDirOverride)
    {
        var baseResolved = _configService.Load(repoRootOrStartPath, new ConfigLoadOptions(Tool: "unity-project-bootstrap"));
        var repoRoot = baseResolved.RepoRoot;
        var merged = (JsonObject)baseResolved.Root.DeepClone();
        ResolvePathAnchors(merged, repoRoot);

        foreach (var rawConfigPath in extraConfigFiles)
        {
            var fullConfigPath = Path.GetFullPath(rawConfigPath);
            if (!File.Exists(fullConfigPath))
                throw new ConfigUsageException($"Configuration file not found: '{fullConfigPath}'.");

            var ext = Path.GetExtension(fullConfigPath).ToLowerInvariant();
            if (ext is not (".yaml" or ".yml" or ".json"))
                throw new ConfigUsageException($"Expected a .yaml, .yml or .json configuration file: '{fullConfigPath}'.");

            var layer = ParseConfigLayer(fullConfigPath, ext);
            var layerDir = Path.GetDirectoryName(fullConfigPath) ?? repoRoot;
            ResolvePathAnchors(layer, layerDir);
            YamlJsonConverter.MergeInto(merged, layer);
        }

        var game = BindRequired<BootstrapGameSection>(merged, "game");
        if (string.IsNullOrWhiteSpace(game.UnityVersion))
            throw new ConfigUsageException("Missing required configuration value 'game.unityVersion'.");

        var datasets = BindRequired<BootstrapDatasetsSection>(merged, "datasets");
        if (string.IsNullOrWhiteSpace(datasets.ExportedProjectDir))
            throw new ConfigUsageException("Missing required configuration value 'datasets.exportedProjectDir'.");
        if (string.IsNullOrWhiteSpace(datasets.LoweredRoot))
            throw new ConfigUsageException("Missing required configuration value 'datasets.loweredRoot'.");

        var unityProject = BindOptional<BootstrapUnityProjectSection>(merged, "unityProject");
        var section = BindOptional<UnityBootstrapSectionConfig>(merged, "unityProjectBootstrap")
                      ?? new UnityBootstrapSectionConfig();

        var resolvedTargetDir = !string.IsNullOrWhiteSpace(targetDirOverride)
            ? Path.GetFullPath(targetDirOverride)
            : !string.IsNullOrWhiteSpace(section.TargetDir)
                ? section.TargetDir
                : unityProject?.LocalDir;
        if (string.IsNullOrWhiteSpace(resolvedTargetDir))
        {
            throw new ConfigUsageException(
                "Missing target Unity project directory. Set unityProject.localDir in game.local.yaml, unityProjectBootstrap.targetDir, or pass --target-dir.");
        }

        var templateDir = string.IsNullOrWhiteSpace(section.TemplateDir)
            ? Path.GetFullPath("unity-project/template", repoRoot)
            : Path.IsPathRooted(section.TemplateDir)
                ? Path.GetFullPath(section.TemplateDir)
                : Path.GetFullPath(section.TemplateDir, repoRoot);

        var primaryAssembly = string.IsNullOrWhiteSpace(section.PrimaryAssembly) ? null : section.PrimaryAssembly.Trim();
        var primaryAssemblyDest = PathSafety.NormalizeRelativePath(section.PrimaryAssemblyDest);

        var localAssemblies = new List<LocalAssemblySpec>(section.LocalAssemblies.Count);
        foreach (var asm in section.LocalAssemblies)
        {
            if (string.IsNullOrWhiteSpace(asm.Name))
                throw new ConfigUsageException("unityProjectBootstrap.localAssemblies[].name must be non-empty.");
            localAssemblies.Add(new LocalAssemblySpec
            {
                Name = asm.Name.Trim(),
                SourceDir = string.IsNullOrWhiteSpace(asm.SourceDir) ? null : asm.SourceDir.Trim(),
                DestDir = PathSafety.NormalizeRelativePath(asm.DestDir),
                StubDll = string.IsNullOrWhiteSpace(asm.StubDll) ? null : PathSafety.NormalizeRelativePath(asm.StubDll),
                References = asm.References.Select(r => r.Trim()).Where(r => r.Length > 0).ToList(),
                AllowUnsafeCode = asm.AllowUnsafeCode,
                AutoReferenced = asm.AutoReferenced,
                AllowUnresolved = asm.AllowUnresolved,
            });
        }

        var externalPlugins = new List<ExternalPluginSpec>(section.ExternalPlugins.Count);
        foreach (var ext in section.ExternalPlugins)
        {
            if (string.IsNullOrWhiteSpace(ext.Source))
                throw new ConfigUsageException("unityProjectBootstrap.externalPlugins[].source must be non-empty.");
            externalPlugins.Add(new ExternalPluginSpec
            {
                Source = Path.IsPathRooted(ext.Source) ? Path.GetFullPath(ext.Source) : Path.GetFullPath(ext.Source, repoRoot),
                Dest = PathSafety.NormalizeRelativePath(ext.Dest),
                PreserveMeta = ext.PreserveMeta,
            });
        }

        var rebindPlugins = new List<RebindPluginSpec>(section.RebindPlugins.Count);
        foreach (var plugin in section.RebindPlugins)
        {
            rebindPlugins.Add(new RebindPluginSpec
            {
                Dll = PathSafety.NormalizeRelativePath(plugin.Dll),
                AllowUnresolved = plugin.AllowUnresolved,
            });
        }

        var removePlugins = section.RemovePlugins.Select(p => PathSafety.NormalizeRelativePath(p)).ToList();
        var dummyShaderDirs = section.DummyShaderDirs.Select(p => PathSafety.NormalizeRelativePath(p)).ToList();
        var dummyComputeDirs = section.DummyComputeDirs.Select(p => PathSafety.NormalizeRelativePath(p)).ToList();

        var unpackResources = new List<UnpackPackageResourceSpec>(section.UnpackPackageResources.Count);
        foreach (var spec in section.UnpackPackageResources)
        {
            var prefix = spec.PackagePrefix.Trim();
            if (string.IsNullOrEmpty(prefix) || prefix.Contains('/') || prefix.Contains('\\') || prefix.Contains("..", StringComparison.Ordinal))
                throw new ConfigUsageException($"Invalid packagePrefix '{spec.PackagePrefix}': expected a package directory name prefix without path separators or '..'.");
            if (string.IsNullOrWhiteSpace(spec.UnitypackageGlob))
                throw new ConfigUsageException("unityProjectBootstrap.unpackPackageResources[].unitypackageGlob must be non-empty.");
            unpackResources.Add(new UnpackPackageResourceSpec
            {
                PackagePrefix = prefix,
                UnitypackageGlob = spec.UnitypackageGlob.Trim(),
                IncludePrefix = PathSafety.NormalizeRelativePath(spec.IncludePrefix),
            });
        }

        if (section.UrpMaterialVersion is <= 0)
            throw new ConfigUsageException("unityProjectBootstrap.urpMaterialVersion must be a positive integer.");

        var phase = ParsePhase(phaseOverride ?? section.Phase);
        var dryRun = dryRunOverride ?? section.DryRun;

        return new ResolvedUnityBootstrapConfig(
            RepoRoot: repoRoot,
            UnityVersion: game.UnityVersion.Trim(),
            TargetDir: Path.GetFullPath(resolvedTargetDir),
            ExportedProjectDir: Path.GetFullPath(datasets.ExportedProjectDir),
            LoweredRoot: Path.GetFullPath(datasets.LoweredRoot),
            TemplateDir: templateDir,
            PrimaryAssembly: primaryAssembly,
            PrimaryAssemblyDest: primaryAssemblyDest,
            ExcludeFiles: section.ExcludeFiles,
            ExcludeAssets: section.ExcludeAssets,
            Packages: section.Packages,
            LocalAssemblies: localAssemblies,
            ExternalPlugins: externalPlugins,
            RebindPlugins: rebindPlugins,
            RemovePlugins: removePlugins,
            UnpackPackageResources: unpackResources,
            RemapShaders: section.RemapShaders,
            DummyShaderDirs: dummyShaderDirs,
            DedupDummyShaders: section.DedupDummyShaders,
            RemapComputes: section.RemapComputes,
            DummyComputeDirs: dummyComputeDirs,
            FixSerializeRefV1: section.FixSerializeRefV1,
            UrpMaterialVersion: section.UrpMaterialVersion,
            UnityExe: string.IsNullOrWhiteSpace(unityProject?.UnityExe) ? null : unityProject.UnityExe.Trim(),
            Phase: phase,
            DryRun: dryRun);
    }

    private static JsonObject ParseConfigLayer(string fullPath, string ext)
    {
        var text = File.ReadAllText(fullPath);
        if (ext == ".json")
        {
            var parsed = JsonNode.Parse(text);
            if (parsed is null) return new JsonObject();
            if (parsed is not JsonObject obj)
                throw new ConfigUsageException($"Configuration file '{fullPath}' must contain a JSON object.");
            return obj;
        }

        return YamlJsonConverter.ParseYamlObject(text, fullPath);
    }

    private static T BindRequired<T>(JsonObject root, string key)
    {
        var value = BindOptional<T>(root, key);
        if (value is null)
            throw new ConfigUsageException($"Missing required configuration section '{key}'.");
        return value;
    }

    private static T? BindOptional<T>(JsonObject root, string key)
    {
        if (!root.TryGetPropertyValue(key, out var node) || node is null)
            return default;
        return node.Deserialize<T>(BindOptions);
    }

    private static void ResolvePathAnchors(JsonObject root, string baseDir)
    {
        foreach (var anchor in PathAnchors)
            ResolveAnchorAt(root, anchor, 0, baseDir);
    }

    private static void ResolveAnchorAt(JsonNode? cursor, string[] segments, int index, string baseDir)
    {
        var segment = segments[index];
        if (cursor is JsonArray array)
        {
            if (segment != "*") return;
            if (index == segments.Length - 1)
            {
                for (var i = 0; i < array.Count; i++)
                {
                    if (array[i] is JsonValue val && val.TryGetValue<string>(out var text) && !string.IsNullOrWhiteSpace(text))
                        array[i] = JsonValue.Create(ResolveRelative(baseDir, text));
                }

                return;
            }

            foreach (var child in array)
                ResolveAnchorAt(child, segments, index + 1, baseDir);
            return;
        }

        if (cursor is not JsonObject obj) return;
        if (index == segments.Length - 1)
        {
            if (segment == "*")
            {
                foreach (var key in obj.Select(kv => kv.Key).ToList())
                {
                    if (obj[key] is JsonValue val && val.TryGetValue<string>(out var text) && !string.IsNullOrWhiteSpace(text))
                        obj[key] = JsonValue.Create(ResolveRelative(baseDir, text));
                }

                return;
            }

            if (obj.TryGetPropertyValue(segment, out var leaf) && leaf is JsonValue leafVal &&
                leafVal.TryGetValue<string>(out var leafText) && !string.IsNullOrWhiteSpace(leafText))
            {
                obj[segment] = JsonValue.Create(ResolveRelative(baseDir, leafText));
            }

            return;
        }

        if (segment == "*")
        {
            foreach (var (_, child) in obj)
                ResolveAnchorAt(child, segments, index + 1, baseDir);
            return;
        }

        if (obj.TryGetPropertyValue(segment, out var next))
            ResolveAnchorAt(next, segments, index + 1, baseDir);
    }

    private static string ResolveRelative(string baseDir, string raw) =>
        Path.IsPathRooted(raw) ? Path.GetFullPath(raw) : Path.GetFullPath(raw, baseDir);
}
