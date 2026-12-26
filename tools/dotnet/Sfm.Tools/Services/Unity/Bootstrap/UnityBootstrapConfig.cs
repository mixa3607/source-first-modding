using System.Text.Json;
using System.Text.Json.Nodes;
using JetBrains.Annotations;
using Sfm.Common.Services;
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
    public bool CreateAsmdef { get; set; } = true;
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
    public List<string>? Exclude { get; set; } = [];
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
    public string? TemplateDir { get; set; }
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
    public bool RemapComputes { get; set; }
    public List<string>? DummyComputeDirs { get; set; } = ["Assets/ComputeShader"];
    public bool RemapSprites { get; set; } = true;
    public string? Phase { get; set; } = "all";
    public bool DryRun { get; set; }
}

public sealed record ResolvedUnityBootstrapConfig
{
    public required string UnityVersion { get; init; }
    public required string TargetDir { get; init; }
    public required string ExportedProjectDir { get; init; }
    public required string PolishedRoot { get; init; }
    public required string TemplateDir { get; init; }
    public string? PrimaryAssembly { get; init; }
    public required string PrimaryAssemblyDest { get; init; }
    public required IReadOnlyList<string> ExcludeFiles { get; init; }
    public required IReadOnlyList<string> ExcludeAssets { get; init; }
    public required IReadOnlyDictionary<string, string> Packages { get; init; }
    public required IReadOnlyList<LocalAssemblySpec> LocalAssemblies { get; init; }
    public required IReadOnlyList<ExternalPluginSpec> ExternalPlugins { get; init; }
    public required IReadOnlyList<RebindPluginSpec> RebindPlugins { get; init; }
    public required IReadOnlyList<string> RemovePlugins { get; init; }
    public required IReadOnlyList<UnpackPackageResourceSpec> UnpackPackageResources { get; init; }
    public required bool RemapShaders { get; init; }
    public required IReadOnlyList<string> DummyShaderDirs { get; init; }
    public required bool RemapComputes { get; init; }
    public required IReadOnlyList<string> DummyComputeDirs { get; init; }
    public required bool RemapSprites { get; init; }
    public string? UnityExe { get; init; }
    public required UnityBootstrapPhase Phase { get; init; }
    public required bool DryRun { get; init; }
    public string? UnityDatabasePath { get; init; }
    public string? DecompiledRoot { get; init; }
    public string? Il2CppDatabasePath { get; init; }
    public string? ReconstructedShadersDir { get; init; }
}

public sealed class UnityBootstrapConfigLoader(RepoConfigService configService)
{
    private static readonly JsonSerializerOptions BindOptions = new()
    {
        PropertyNameCaseInsensitive = true,
    };

    private static readonly string[][] PathAnchors =
    [
        ["datasets", "exportedProjectDir"],
        ["datasets", "decompiledRoot"],
        ["datasets", "polishedRoot"],
        ["datasets", "il2cppDatabase"],
        ["datasets", "unityDatabase"],
        ["datasets", "reconstructedShadersRoot"],
        ["unityProject", "localDir"],
        ["unityProject", "unityExe"],
        ["unityProjectBootstrap", "targetDir"],
        ["unityProjectBootstrap", "templateDir"],
        ["unityProjectBootstrap", "externalPlugins", "*", "source"],
        ["unityProjectBootstrap", "localAssemblies", "*", "sourceDir"],
    ];

    private readonly RepoConfigService _configService = configService;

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
            ResolvePathAnchors(layer, repoRoot);
            YamlJsonConverter.MergeInto(merged, layer);
        }

        var unityVersion = GetString(merged, "game", "unityVersion")
                           ?? throw new ConfigUsageException("Missing required configuration value 'game.unityVersion'.");
        var exportedProjectDir = GetString(merged, "datasets", "exportedProjectDir")
                                 ?? throw new ConfigUsageException("Missing required configuration value 'datasets.exportedProjectDir'.");
        var polishedRoot = GetString(merged, "datasets", "polishedRoot")
                           ?? throw new ConfigUsageException("Missing required configuration value 'datasets.polishedRoot'.");
        var decompiledRoot = GetString(merged, "datasets", "decompiledRoot");
        var il2CppDatabasePath = GetString(merged, "datasets", "il2cppDatabase");
        var unityDatabasePath = GetString(merged, "datasets", "unityDatabase");
        var reconstructedShadersDir = GetString(merged, "datasets", "reconstructedShadersRoot")
                                      ?? Path.Combine(repoRoot, "extracted", "reconstructed-shaders", "overrides");

        var section = BindSection<UnityBootstrapSectionConfig>(merged, "unityProjectBootstrap")
                      ?? new UnityBootstrapSectionConfig();

        var resolvedTargetDir = !string.IsNullOrWhiteSpace(targetDirOverride)
            ? ResolvePath(Environment.CurrentDirectory, targetDirOverride)
            : !string.IsNullOrWhiteSpace(section.TargetDir)
                ? section.TargetDir
                : GetString(merged, "unityProject", "localDir");
        if (string.IsNullOrWhiteSpace(resolvedTargetDir))
        {
            throw new ConfigUsageException(
                "Missing target Unity project directory. Set unityProject.localDir in game.local.yaml, unityProjectBootstrap.targetDir, or pass --target-dir.");
        }

        return new ResolvedUnityBootstrapConfig
        {
            UnityVersion = unityVersion,
            TargetDir = resolvedTargetDir,
            ExportedProjectDir = exportedProjectDir,
            PolishedRoot = polishedRoot,
            TemplateDir = string.IsNullOrWhiteSpace(section.TemplateDir)
                ? Path.Combine(repoRoot, "unity-project", "template")
                : section.TemplateDir,
            PrimaryAssembly = string.IsNullOrWhiteSpace(section.PrimaryAssembly) ? null : section.PrimaryAssembly.Trim(),
            PrimaryAssemblyDest = string.IsNullOrWhiteSpace(section.PrimaryAssemblyDest)
                ? "Assets/Scripts/Assembly-CSharp"
                : section.PrimaryAssemblyDest.Trim().Replace('\\', '/'),
            ExcludeFiles = section.ExcludeFiles ?? [],
            ExcludeAssets = section.ExcludeAssets ?? [],
            Packages = section.Packages ?? new Dictionary<string, string>(StringComparer.Ordinal),
            LocalAssemblies = section.LocalAssemblies ?? [],
            ExternalPlugins = section.ExternalPlugins ?? [],
            RebindPlugins = section.RebindPlugins ?? [],
            RemovePlugins = section.RemovePlugins ?? [],
            UnpackPackageResources = section.UnpackPackageResources ?? [],
            RemapShaders = section.RemapShaders,
            DummyShaderDirs = section.DummyShaderDirs ?? [],
            RemapComputes = section.RemapComputes,
            DummyComputeDirs = section.DummyComputeDirs ?? [],
            RemapSprites = section.RemapSprites,
            UnityExe = GetString(merged, "unityProject", "unityExe"),
            Phase = ParsePhase(phaseOverride ?? section.Phase ?? "all"),
            DryRun = dryRunOverride ?? section.DryRun,
            UnityDatabasePath = unityDatabasePath,
            DecompiledRoot = decompiledRoot,
            Il2CppDatabasePath = il2CppDatabasePath,
            ReconstructedShadersDir = reconstructedShadersDir,
        };
    }

    private static string? GetString(JsonObject root, string section, string key) =>
        root.TryGetPropertyValue(section, out var secNode) &&
        secNode is JsonObject secObj &&
        secObj.TryGetPropertyValue(key, out var valNode) &&
        valNode is JsonValue jv &&
        jv.TryGetValue<string>(out var text) &&
        !string.IsNullOrWhiteSpace(text)
            ? text.Trim()
            : null;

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
        if (WslInterop.IsWindowsPath(trimmed))
            return trimmed;
        return Path.IsPathRooted(trimmed) ? Path.GetFullPath(trimmed) : Path.GetFullPath(trimmed, baseDir);
    }
}
