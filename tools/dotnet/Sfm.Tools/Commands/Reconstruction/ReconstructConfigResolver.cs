using Microsoft.CodeAnalysis.CSharp;
using Sfm.Common.Services.Config;
using Sfm.Tools.Services.Reconstruction;
using Sfm.Tools.Services.Reconstruction.Verification;

namespace Sfm.Tools.Commands.Reconstruction;

internal sealed class ReconstructConfigResolver(RepoConfigService configService)
{
    private readonly RepoConfigService _configService = configService;

    public ResolvedConfig LoadConfig(string repoRoot) =>
        _configService.Load(repoRoot, new ConfigLoadOptions(Tool: "reconstruct"));

    public LanguageVersion ResolveLanguageVersion(ResolvedConfig config, string? overrideValue = null)
    {
        var raw = !string.IsNullOrWhiteSpace(overrideValue)
            ? overrideValue.Trim()
            : config.TryBind<string>("game.langVersion", out var configured) && !string.IsNullOrWhiteSpace(configured)
                ? configured.Trim()
                : null;
        return AssemblyDecompiler.ParseRoslynLanguageVersion(raw);
    }

    public string ResolveScriptingBackend(ResolvedConfig config, string? overrideValue = null)
    {
        var raw = !string.IsNullOrWhiteSpace(overrideValue)
            ? overrideValue.Trim()
            : config.TryBind<string>("game.scriptingBackend", out var configured)
                ? configured!.Trim()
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
        if (config.TryBind<string>("datasets.managedDir", out var configured) && !string.IsNullOrWhiteSpace(configured))
            return config.ResolvePath(configured);

        if (config.TryBind<string>("game.dataDir", out var dataDir) && !string.IsNullOrWhiteSpace(dataDir))
            return Path.Combine(repoRoot, "original", "files", dataDir, "Managed");

        throw new ConfigUsageException(
            "Mono backend requires 'datasets.managedDir' or 'game.dataDir' in game.yaml (or --managed-dir).");
    }

    public string ResolveDatasetPath(ResolvedConfig config, string key, string defaultPath)
    {
        if (config.TryBind<string>(key, out var configured) && !string.IsNullOrWhiteSpace(configured))
            return config.ResolvePath(configured);

        return defaultPath;
    }

    public string ResolveDecompiledRoot(ResolvedConfig config, string repoRoot, string backend)
    {
        var defaultDecompiledRoot = backend == "mono"
            ? Path.Combine(repoRoot, "extracted", "decompiled-cs", "output", "managed")
            : Path.Combine(repoRoot, "extracted", "decompiled-cs", "output", "cpp2il");
        return ResolveDatasetPath(config, "datasets.decompiledRoot", defaultDecompiledRoot);
    }

    public string ResolveReferenceDir(ResolvedConfig config, string repoRoot, string backend) =>
        backend == "mono"
            ? ResolveManagedDir(config, repoRoot)
            : Path.Combine(repoRoot, "extracted", "il2cpp-metadata", "output", "DummyDll");

    public string ResolvePrevDecompiledRoot(string repoRoot, string backend, string? prevVersion, string? prevDir)
    {
        var hasVer = !string.IsNullOrWhiteSpace(prevVersion);
        var hasDir = !string.IsNullOrWhiteSpace(prevDir);
        if (hasVer == hasDir)
            throw new ConfigUsageException("Specify exactly one of --prev <version> or --prev-dir <dir>.");

        var sub = backend == "mono" ? "managed" : "cpp2il";
        return hasDir
            ? Path.GetFullPath(prevDir!)
            : Path.Combine(repoRoot, "extracted", $".prev-{prevVersion!.Trim()}", "decompiled-cs", "output", sub);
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
        Path.Combine(repoRoot, "tools", "dotnet", ".cache", "reconstruction", "references");

    public IReadOnlyDictionary<string, HashSet<string>> LoadIcfAliases(ResolvedConfig config)
    {
        var map = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        if (!config.TryBind<List<IcfAliasRule>>("reconstruct.icfAliases", out var rules) || rules is null)
            return map;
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

    public IReadOnlyList<string> LoadConfiguredUserAssemblies(ResolvedConfig config)
    {
        if (!config.TryBind<List<string>>("reconstruct.userAssemblies", out var configured) || configured is null)
            return [];

        var list = new List<string>(configured.Count);
        foreach (var name in configured)
        {
            if (string.IsNullOrWhiteSpace(name))
                throw new ConfigUsageException("Configuration key 'reconstruct.userAssemblies' contains an empty assembly name.");

            list.Add(name.Trim());
        }

        return list;
    }

    public IReadOnlySet<string> LoadUserAssemblies(ResolvedConfig config, string targetAssembly)
    {
        var set = new HashSet<string>(StringComparer.Ordinal) { targetAssembly, };
        var configured = LoadConfiguredUserAssemblies(config);
        if (configured.Count == 0)
        {
            set.Add("Assembly-CSharp");
            return set;
        }

        set.UnionWith(configured);
        return set;
    }
}
