using Sfm.Tools.Services.Config;
using Sfm.Tools.Services.Reconstruction.Verification;

namespace Sfm.Tools.Commands.Reconstruction;

internal sealed class ReconstructConfigResolver(IRepoConfigService configService)
{
    private readonly IRepoConfigService _configService = configService;

    public ResolvedConfig LoadConfig(string repoRoot) =>
        _configService.Load(repoRoot, new ConfigLoadOptions(Tool: "reconstruct"));

    public string ResolveScriptingBackend(ResolvedConfig config, string? overrideValue = null)
    {
        var raw = !string.IsNullOrWhiteSpace(overrideValue)
            ? overrideValue.Trim()
            : config.TrySelect("game.scriptingBackend", out var node) && node is not null
                ? (config.Bind<string?>("game.scriptingBackend") ?? "il2cpp").Trim()
                : "il2cpp";
        return raw.ToLowerInvariant() switch
        {
            "il2cpp" => "il2cpp",
            "mono" => "mono",
            _ => throw new ConfigUsageException($"Unsupported game.scriptingBackend '{raw}' (expected 'il2cpp' or 'mono')."),
        };
    }

    public string ResolveManagedDir(ResolvedConfig config, string repoRoot)
    {
        if (config.TrySelect("datasets.managedDir", out var node) && node is not null)
        {
            var configured = config.Bind<string>("datasets.managedDir");
            if (!string.IsNullOrWhiteSpace(configured))
                return config.ResolvePath(configured);
        }

        if (config.TrySelect("game.dataDir", out var dataNode) && dataNode is not null)
        {
            var dataDir = config.Bind<string>("game.dataDir");
            if (!string.IsNullOrWhiteSpace(dataDir))
                return Path.Combine(repoRoot, "original", "files", dataDir, "Managed");
        }

        throw new ConfigUsageException(
            "Mono backend requires 'datasets.managedDir' or 'game.dataDir' in game.yaml (or --managed-dir).");
    }

    public string ResolveDatasetPath(ResolvedConfig config, string key, string defaultPath)
    {
        if (config.TrySelect(key, out var node) && node is not null)
        {
            var configured = config.Bind<string>(key);
            if (!string.IsNullOrWhiteSpace(configured))
                return config.ResolvePath(configured);
        }

        return defaultPath;
    }

    public string ResolveDecompiledRoot(ResolvedConfig config, string repoRoot, string backend)
    {
        var defaultDecompiledRoot = backend == "mono"
            ? Path.Combine(repoRoot, "extracted", "decompiled-cs", "output", "managed")
            : Path.Combine(repoRoot, "extracted", "decompiled-cs", "output", "cpp2il");
        return ResolveDatasetPath(config, "datasets.decompiledRoot", defaultDecompiledRoot);
    }

    public string ResolveIl2CppDatabasePath(ResolvedConfig config, string repoRoot) =>
        ResolveDatasetPath(
            config,
            "datasets.il2cppDatabase",
            Path.Combine(repoRoot, "extracted", "il2cpp-metadata", "output", "il2cpp.sqlite"));

    public string ResolveGameAssemblyPath(ResolvedConfig config, string repoRoot) =>
        ResolveDatasetPath(
            config,
            "datasets.gameAssembly",
            Path.Combine(repoRoot, "original", "files", "GameAssembly.dll"));

    public string ResolveCpp2IlOutputDir(ResolvedConfig config, string repoRoot) =>
        ResolveDatasetPath(
            config,
            "datasets.cpp2ilOutput",
            Path.Combine(repoRoot, "extracted", "cpp2il", "output"));

    public string ResolveReferenceCacheDir(string repoRoot) =>
        Path.Combine(repoRoot, "tools", "Sfm.Tools", ".cache", "reconstruction", "references");

    public IReadOnlyDictionary<string, HashSet<string>> LoadIcfAliases(ResolvedConfig config)
    {
        var map = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        if (!config.TrySelect("reconstruct.icfAliases", out var node) || node is null)
            return map;

        var rules = config.Bind<List<IcfAliasRule>>("reconstruct.icfAliases");
        foreach (var rule in rules)
        {
            if (string.IsNullOrWhiteSpace(rule.Native) || rule.Aliases is null || rule.Aliases.Count == 0)
            {
                throw new ConfigUsageException(
                    "Each entry in 'reconstruct.icfAliases' must declare non-empty 'native' and 'aliases'.");
            }

            if (!map.TryGetValue(rule.Native, out var set))
            {
                set = new HashSet<string>(StringComparer.Ordinal);
                map[rule.Native] = set;
            }

            foreach (var alias in rule.Aliases)
            {
                if (string.IsNullOrWhiteSpace(alias))
                {
                    throw new ConfigUsageException(
                        $"Entry '{rule.Native}' in 'reconstruct.icfAliases' contains an empty alias.");
                }

                set.Add(alias);
            }
        }

        return map;
    }

    public IReadOnlySet<string> LoadUserAssemblies(ResolvedConfig config, string targetAssembly)
    {
        var set = new HashSet<string>(StringComparer.Ordinal) { targetAssembly, };
        if (!config.TrySelect("reconstruct.userAssemblies", out var node) || node is null)
        {
            set.Add("Assembly-CSharp");
            return set;
        }

        var configured = config.Bind<List<string>>("reconstruct.userAssemblies");
        foreach (var name in configured)
        {
            if (string.IsNullOrWhiteSpace(name))
            {
                throw new ConfigUsageException("Configuration key 'reconstruct.userAssemblies' contains an empty assembly name.");
            }

            set.Add(name.Trim());
        }

        return set;
    }
}
