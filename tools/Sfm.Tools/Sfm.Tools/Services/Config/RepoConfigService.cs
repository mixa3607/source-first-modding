using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace Sfm.Tools.Services.Config;

public enum ConfigLayerStatus
{
    Loaded,
    Missing,
    SkippedNoLocal,
}

public sealed record ConfigLayerInfo(
    string Label,
    string FullPath,
    ConfigLayerStatus Status,
    JsonObject? Data);

public sealed record ConfigLoadOptions(
    string? Tool = null,
    string? DefaultsPath = null,
    bool IncludeLocal = true);

public sealed record ConfigExplainLayer(
    string Layer,
    ConfigLayerStatus Status,
    bool HasValue,
    JsonNode? Value);

public sealed record ConfigExplanation(
    string Selector,
    bool Found,
    JsonNode? Value,
    string? EffectiveLayer,
    IReadOnlyList<ConfigExplainLayer> Layers);

public sealed class ResolvedConfig
{
    private static readonly JsonSerializerOptions BindOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        Converters =
        {
            new JsonStringEnumConverter(),
        },
    };

    public string RepoRoot { get; }

    public JsonObject Root { get; }

    public IReadOnlyList<ConfigLayerInfo> Layers { get; }

    internal ResolvedConfig(string repoRoot, JsonObject root, IReadOnlyList<ConfigLayerInfo> layers)
    {
        RepoRoot = repoRoot;
        Root = root;
        Layers = layers;
    }

    public bool TrySelect(string selector, out JsonNode? value)
    {
        return TrySelect(ConfigSelector.Parse(selector), out value);
    }

    public bool TrySelect(ConfigSelector selector, out JsonNode? value)
    {
        return selector.TrySelect(Root, out value);
    }

    public ConfigExplanation Explain(ConfigSelector selector)
    {
        var found = selector.TrySelect(Root, out var effectiveValue);
        var trace = new List<ConfigExplainLayer>(Layers.Count);
        string? effectiveLayer = null;

        foreach (var layer in Layers)
        {
            if (layer.Status != ConfigLayerStatus.Loaded || layer.Data is null)
            {
                trace.Add(new ConfigExplainLayer(layer.Label, layer.Status, HasValue: false, Value: null));
                continue;
            }

            var hasValue = selector.TrySelect(layer.Data, out var layerValue);
            if (hasValue)
            {
                effectiveLayer = layer.Label;
            }

            trace.Add(new ConfigExplainLayer(layer.Label, layer.Status, hasValue, layerValue?.DeepClone()));
        }

        return new ConfigExplanation(
            selector.Raw,
            found,
            effectiveValue?.DeepClone(),
            effectiveLayer,
            trace);
    }

    public T Bind<T>(string? sectionSelector = null)
    {
        JsonNode? target = Root;
        if (!string.IsNullOrWhiteSpace(sectionSelector))
        {
            var parsed = ConfigSelector.Parse(sectionSelector);
            if (!parsed.TrySelect(Root, out target) || target is null)
            {
                throw new ConfigQueryException($"Configuration section '{sectionSelector}' was not found or is null.");
            }
        }

        var bound = target.Deserialize<T>(BindOptions);
        return bound ?? throw new ConfigQueryException($"Configuration section '{sectionSelector ?? "."}' deserialized to null.");
    }

    public string ResolvePath(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            throw new ConfigUsageException("Path cannot be empty.");
        }

        return Path.IsPathRooted(path)
            ? Path.GetFullPath(path)
            : Path.GetFullPath(path, RepoRoot);
    }
}

public interface IRepoConfigService
{
    string FindRepoRoot(string? startPath = null);

    ResolvedConfig Load(string? repoRootOrStartPath = null, ConfigLoadOptions? options = null);
}

public sealed partial class RepoConfigService(IRepoManager repoManager) : IRepoConfigService
{
    private readonly IRepoManager _repoManager = repoManager;

    [GeneratedRegex(@"^[A-Za-z0-9][A-Za-z0-9._-]*$")]
    private static partial Regex ToolSlugRegex();

    public string FindRepoRoot(string? startPath = null)
    {
        var probe = string.IsNullOrWhiteSpace(startPath)
            ? Directory.GetCurrentDirectory()
            : Path.GetFullPath(startPath);

        if (File.Exists(probe))
        {
            probe = Path.GetDirectoryName(probe) ?? probe;
        }

        if (!Directory.Exists(probe))
        {
            throw new ConfigUsageException($"Directory does not exist: '{probe}'.");
        }

        try
        {
            return _repoManager.GetRepoRoot(probe);
        }
        catch (Exception ex)
        {
            throw new ConfigUsageException(ex.Message, ex);
        }
    }

    public ResolvedConfig Load(string? repoRootOrStartPath = null, ConfigLoadOptions? options = null)
    {
        options ??= new ConfigLoadOptions();
        var repoRoot = FindRepoRoot(repoRootOrStartPath);
        var tool = NormalizeToolSlug(options.Tool);

        var layerSpecs = BuildLayerSpecs(repoRoot, tool, options.DefaultsPath, options.IncludeLocal);
        var merged = new JsonObject();
        var layerInfos = new List<ConfigLayerInfo>(layerSpecs.Count);

        foreach (var spec in layerSpecs)
        {
            if (spec.SkipNoLocal)
            {
                layerInfos.Add(new ConfigLayerInfo(spec.Label, spec.FullPath, ConfigLayerStatus.SkippedNoLocal, null));
                continue;
            }

            if (!File.Exists(spec.FullPath))
            {
                if (spec.Required)
                {
                    throw new ConfigUsageException($"Required configuration file not found: '{spec.FullPath}'.");
                }

                layerInfos.Add(new ConfigLayerInfo(spec.Label, spec.FullPath, ConfigLayerStatus.Missing, null));
                continue;
            }

            if (spec.RequireWithinRepo)
            {
                EnsureContainedInRepo(repoRoot, spec.FullPath, spec.Label);
            }

            var yamlText = File.ReadAllText(spec.FullPath);
            var parsed = YamlJsonConverter.ParseYamlObject(yamlText, spec.Label);
            YamlJsonConverter.MergeInto(merged, parsed);
            layerInfos.Add(new ConfigLayerInfo(spec.Label, spec.FullPath, ConfigLayerStatus.Loaded, parsed));
        }

        return new ResolvedConfig(repoRoot, merged, layerInfos);
    }

    private static string? NormalizeToolSlug(string? tool)
    {
        if (string.IsNullOrWhiteSpace(tool))
        {
            return null;
        }

        var trimmed = tool.Trim();
        if (!ToolSlugRegex().IsMatch(trimmed) || trimmed.Contains("..", StringComparison.Ordinal))
        {
            throw new ConfigUsageException(
                $"Invalid tool name '{tool}'. Expected a single slug matching [A-Za-z0-9][A-Za-z0-9._-]* without '..'.");
        }

        return trimmed;
    }

    private static List<LayerSpec> BuildLayerSpecs(
        string repoRoot,
        string? tool,
        string? defaultsPath,
        bool includeLocal)
    {
        var specs = new List<LayerSpec>(5);

        // 1. Tool defaults layer (explicit --defaults or tools/deno/<tool>/appsettings.yaml)
        if (!string.IsNullOrWhiteSpace(defaultsPath))
        {
            var resolvedDefaults = Path.GetFullPath(defaultsPath);
            var label = TryMakeRepoRelative(repoRoot, resolvedDefaults);
            specs.Add(new LayerSpec(label, resolvedDefaults, Required: true, SkipNoLocal: false, RequireWithinRepo: false));
        }
        else if (tool is not null)
        {
            var rel = $"tools/deno/{tool}/appsettings.yaml";
            specs.Add(new LayerSpec(rel, Path.Combine(repoRoot, "tools", "deno", tool, "appsettings.yaml"),
                Required: false, SkipNoLocal: false, RequireWithinRepo: true));
        }

        // 2. game.yaml (required root manifest)
        specs.Add(new LayerSpec(
            RepoManager.RepoRootMarkerFile,
            Path.Combine(repoRoot, RepoManager.RepoRootMarkerFile),
            Required: true,
            SkipNoLocal: false,
            RequireWithinRepo: true));

        // 3. config/<tool>.yaml (optional project-level tool overrides)
        if (tool is not null)
        {
            var rel = $"config/{tool}.yaml";
            specs.Add(new LayerSpec(rel, Path.Combine(repoRoot, "config", $"{tool}.yaml"),
                Required: false, SkipNoLocal: false, RequireWithinRepo: true));
        }

        // 4. game.local.yaml (optional machine-local overrides)
        specs.Add(new LayerSpec(
            "game.local.yaml",
            Path.Combine(repoRoot, "game.local.yaml"),
            Required: false,
            SkipNoLocal: !includeLocal,
            RequireWithinRepo: true));

        // 5. config/<tool>.local.yaml (optional machine-local tool overrides)
        if (tool is not null)
        {
            var rel = $"config/{tool}.local.yaml";
            specs.Add(new LayerSpec(rel, Path.Combine(repoRoot, "config", $"{tool}.local.yaml"),
                Required: false, SkipNoLocal: !includeLocal, RequireWithinRepo: true));
        }

        return specs;
    }

    private static void EnsureContainedInRepo(string repoRoot, string filePath, string label)
    {
        var normalizedRoot = Path.GetFullPath(repoRoot).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var normalizedFile = Path.GetFullPath(filePath);
        var rootWithSep = normalizedRoot + Path.DirectorySeparatorChar;
        if (!normalizedFile.StartsWith(rootWithSep, StringComparison.Ordinal))
        {
            throw new ConfigUsageException($"Configuration file '{label}' escapes repository root '{repoRoot}'.");
        }

        // Reject symbolic links on the file itself or any intermediate directory inside the repo.
        var fileInfo = new FileInfo(normalizedFile);
        if (fileInfo.LinkTarget is not null)
        {
            throw new ConfigUsageException($"Configuration file '{label}' cannot be a symbolic link.");
        }

        var parent = fileInfo.Directory;
        while (parent is not null && !string.Equals(
                   parent.FullName.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
                   normalizedRoot,
                   StringComparison.Ordinal))
        {
            if (parent.LinkTarget is not null)
            {
                throw new ConfigUsageException($"Configuration path '{label}' traverses a symbolic link directory '{parent.FullName}'.");
            }

            parent = parent.Parent;
        }
    }

    private static string TryMakeRepoRelative(string repoRoot, string fullPath)
    {
        var rel = Path.GetRelativePath(repoRoot, fullPath);
        return !rel.StartsWith("..", StringComparison.Ordinal) && !Path.IsPathRooted(rel)
            ? rel.Replace('\\', '/')
            : fullPath;
    }

    private readonly record struct LayerSpec(
        string Label,
        string FullPath,
        bool Required,
        bool SkipNoLocal,
        bool RequireWithinRepo);
}
