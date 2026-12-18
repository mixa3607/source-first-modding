using System.Text.Json;
using System.Text.Json.Nodes;
using JetBrains.Annotations;
using Sfm.Common.Services.Config;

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
    public List<string>? References { get; set; } = [];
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
    public string? TemplateDir { get; set; } = "unity-project/template";
    public string? PrimaryAssembly { get; set; } = "Assembly-CSharp";
    public string? PrimaryAssemblyDest { get; set; } = "Assets/Scripts/Assembly-CSharp";
    public List<string>? ExcludeFiles { get; set; } = ["Cpp2ILInjected/**", "*.csproj", "bin/**", "obj/**"];
    public List<string>? ExcludeAssets { get; set; } = ["StreamingAssets/aa", "StreamingAssets/aa.meta"];
    public Dictionary<string, string>? Packages { get; set; } = new(StringComparer.Ordinal);
    public List<LocalAssemblySpec>? LocalAssemblies { get; set; } = [];
    public List<ExternalPluginSpec>? ExternalPlugins { get; set; } = [];
    public List<RebindPluginSpec>? RebindPlugins { get; set; } = [];
    public List<string>? RemovePlugins { get; set; } = [];
    public List<UnpackPackageResourceSpec>? UnpackPackageResources { get; set; } = [];
    public bool RemapShaders { get; set; } = true;
    public List<string>? DummyShaderDirs { get; set; } = ["Assets/Shader"];
    public bool DedupDummyShaders { get; set; }
    public bool RemapComputes { get; set; }
    public List<string>? DummyComputeDirs { get; set; } = [];
    public bool FixSerializeRefV1 { get; set; }
    public int? UrpMaterialVersion { get; set; }
    public string? Phase { get; set; } = "all";
    public bool DryRun { get; set; }
}

[UsedImplicitly(ImplicitUseTargetFlags.WithMembers)]
internal sealed class BootstrapGameSection
{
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
        ["unityProject", "unityExe"],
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

            var layer = ParseConfigLayer(fullConfigPath);
            ResolvePathAnchors(layer, Path.GetDirectoryName(fullConfigPath) ?? repoRoot);
            YamlJsonConverter.MergeInto(merged, layer);
        }

        var game = BindSection<BootstrapGameSection>(merged, "game")
                   ?? throw new ConfigUsageException("Missing required configuration section 'game'.");
        if (string.IsNullOrWhiteSpace(game.UnityVersion))
            throw new ConfigUsageException("Missing required configuration value 'game.unityVersion'.");

        var datasets = BindSection<BootstrapDatasetsSection>(merged, "datasets")
                       ?? throw new ConfigUsageException("Missing required configuration section 'datasets'.");
        if (string.IsNullOrWhiteSpace(datasets.ExportedProjectDir))
            throw new ConfigUsageException("Missing required configuration value 'datasets.exportedProjectDir'.");
        if (string.IsNullOrWhiteSpace(datasets.LoweredRoot))
            throw new ConfigUsageException("Missing required configuration value 'datasets.loweredRoot'.");

        var unityProject = BindSection<BootstrapUnityProjectSection>(merged, "unityProject");
        var section = BindSection<UnityBootstrapSectionConfig>(merged, "unityProjectBootstrap")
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

        var templateDir = ResolvePath(repoRoot, string.IsNullOrWhiteSpace(section.TemplateDir) ? "unity-project/template" : section.TemplateDir);
        var primaryAssembly = string.IsNullOrWhiteSpace(section.PrimaryAssembly) ? null : section.PrimaryAssembly.Trim();
        var primaryAssemblyDest = string.IsNullOrWhiteSpace(section.PrimaryAssemblyDest)
            ? "Assets/Scripts/Assembly-CSharp"
            : section.PrimaryAssemblyDest.Trim().Replace('\\', '/');

        var localAssemblies = (section.LocalAssemblies ?? []).Select(asm => new LocalAssemblySpec
        {
            Name = asm.Name.Trim(),
            SourceDir = string.IsNullOrWhiteSpace(asm.SourceDir) ? null : asm.SourceDir.Trim(),
            DestDir = asm.DestDir.Trim().Replace('\\', '/'),
            StubDll = string.IsNullOrWhiteSpace(asm.StubDll) ? null : asm.StubDll.Trim().Replace('\\', '/'),
            References = (asm.References ?? []).Select(r => r.Trim()).Where(r => r.Length > 0).ToList(),
            AllowUnsafeCode = asm.AllowUnsafeCode,
            AutoReferenced = asm.AutoReferenced,
            AllowUnresolved = asm.AllowUnresolved,
        }).ToList();

        var externalPlugins = (section.ExternalPlugins ?? []).Select(ext => new ExternalPluginSpec
        {
            Source = ResolvePath(repoRoot, ext.Source),
            Dest = ext.Dest.Trim().Replace('\\', '/'),
            PreserveMeta = ext.PreserveMeta,
        }).ToList();

        var rebindPlugins = (section.RebindPlugins ?? []).Select(p => new RebindPluginSpec
        {
            Dll = p.Dll.Trim().Replace('\\', '/'),
            AllowUnresolved = p.AllowUnresolved,
        }).ToList();

        var unpackResources = (section.UnpackPackageResources ?? []).Select(spec => new UnpackPackageResourceSpec
        {
            PackagePrefix = spec.PackagePrefix.Trim(),
            UnitypackageGlob = spec.UnitypackageGlob.Trim(),
            IncludePrefix = spec.IncludePrefix.Trim().Replace('\\', '/').TrimEnd('/'),
        }).ToList();

        return new ResolvedUnityBootstrapConfig(
            RepoRoot: repoRoot,
            UnityVersion: game.UnityVersion.Trim(),
            TargetDir: IsWindowsDrivePath(resolvedTargetDir) ? resolvedTargetDir : Path.GetFullPath(resolvedTargetDir),
            ExportedProjectDir: ResolvePath(repoRoot, datasets.ExportedProjectDir),
            LoweredRoot: ResolvePath(repoRoot, datasets.LoweredRoot),
            TemplateDir: templateDir,
            PrimaryAssembly: primaryAssembly,
            PrimaryAssemblyDest: primaryAssemblyDest,
            ExcludeFiles: section.ExcludeFiles ?? [],
            ExcludeAssets: section.ExcludeAssets ?? [],
            Packages: section.Packages ?? new Dictionary<string, string>(StringComparer.Ordinal),
            LocalAssemblies: localAssemblies,
            ExternalPlugins: externalPlugins,
            RebindPlugins: rebindPlugins,
            RemovePlugins: (section.RemovePlugins ?? []).Select(p => p.Trim().Replace('\\', '/')).ToList(),
            UnpackPackageResources: unpackResources,
            RemapShaders: section.RemapShaders,
            DummyShaderDirs: (section.DummyShaderDirs ?? []).Select(p => p.Trim().Replace('\\', '/')).ToList(),
            DedupDummyShaders: section.DedupDummyShaders,
            RemapComputes: section.RemapComputes,
            DummyComputeDirs: (section.DummyComputeDirs ?? []).Select(p => p.Trim().Replace('\\', '/')).ToList(),
            FixSerializeRefV1: section.FixSerializeRefV1,
            UrpMaterialVersion: section.UrpMaterialVersion,
            UnityExe: string.IsNullOrWhiteSpace(unityProject?.UnityExe) ? null : unityProject.UnityExe.Trim(),
            Phase: ParsePhase(phaseOverride ?? section.Phase ?? "all"),
            DryRun: dryRunOverride ?? section.DryRun);
    }

    internal static bool IsWindowsDrivePath(string path) =>
        path.Length >= 3 && char.IsAsciiLetter(path[0]) && path[1] == ':' && path[2] is '\\' or '/';

    private static JsonObject ParseConfigLayer(string fullPath)
    {
        var ext = Path.GetExtension(fullPath).ToLowerInvariant();
        if (ext is not (".yaml" or ".yml" or ".json"))
            throw new ConfigUsageException($"Expected a .yaml, .yml or .json configuration file: '{fullPath}'.");

        var text = File.ReadAllText(fullPath);
        if (ext != ".json")
            return YamlJsonConverter.ParseYamlObject(text, fullPath);

        try
        {
            var parsed = JsonNode.Parse(text);
            return parsed switch
            {
                null => new JsonObject(),
                JsonObject obj => obj,
                _ => throw new ConfigUsageException($"Configuration file '{fullPath}' must contain a JSON object."),
            };
        }
        catch (JsonException ex)
        {
            throw new ConfigUsageException($"Invalid JSON in '{fullPath}': {ex.Message}", ex);
        }
    }

    private static T? BindSection<T>(JsonObject root, string key)
    {
        if (!root.TryGetPropertyValue(key, out var node) || node is null)
            return default;
        try
        {
            return node.Deserialize<T>(BindOptions);
        }
        catch (JsonException ex)
        {
            throw new ConfigUsageException($"Invalid configuration section '{key}': {ex.Message}", ex);
        }
    }

    private static void ResolvePathAnchors(JsonObject root, string baseDir)
    {
        foreach (var anchor in PathAnchors)
            ResolveAnchorAt(root, anchor, 0, baseDir);
    }

    private static void ResolveAnchorAt(JsonNode? cursor, string[] segments, int index, string baseDir)
    {
        var segment = segments[index];
        if (cursor is JsonArray array && segment == "*")
        {
            foreach (var child in array)
                ResolveAnchorAt(child, segments, index + 1, baseDir);
            return;
        }

        if (cursor is not JsonObject obj || !obj.TryGetPropertyValue(segment, out var next))
            return;

        if (index == segments.Length - 1)
        {
            if (next is JsonValue leafVal && leafVal.TryGetValue<string>(out var text) && !string.IsNullOrWhiteSpace(text))
                obj[segment] = JsonValue.Create(ResolvePath(baseDir, text));
            return;
        }

        ResolveAnchorAt(next, segments, index + 1, baseDir);
    }

    private static string ResolvePath(string baseDir, string raw)
    {
        var trimmed = raw.Trim();
        if (IsWindowsDrivePath(trimmed))
            return trimmed;
        return Path.IsPathRooted(trimmed) ? Path.GetFullPath(trimmed) : Path.GetFullPath(trimmed, baseDir);
    }
}
