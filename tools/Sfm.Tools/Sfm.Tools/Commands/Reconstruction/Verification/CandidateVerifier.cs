using Microsoft.Extensions.Logging;
using Sfm.Tools.Services.Config;

namespace Sfm.Tools.Commands.Reconstruction.Verification;

internal sealed class CandidateVerifier(
    IRepoConfigService configService,
    ILogger<CandidateVerifier> logger)
{
    private readonly IRepoConfigService _configService = configService;
    private readonly ILogger<CandidateVerifier> _logger = logger;

    public CheckResult Check(string repoRoot, string fullType, string source, NativeFacts? facts,
        ExtraNativeFacts? extraFacts = null, string assembly = "Assembly-CSharp")
    {
        var config = _configService.Load(repoRoot, new ConfigLoadOptions(Tool: "reconstruct"));
        var dbPath = ResolveDatasetPath(
            config, "datasets.il2cppDatabase", Path.Combine(repoRoot, "extracted", "il2cpp-metadata", "output", "il2cpp.sqlite"));
        var gameAssemblyPath = ResolveDatasetPath(
            config, "datasets.gameAssembly", Path.Combine(repoRoot, "original", "files", "GameAssembly.dll"));
        var cpp2ilOutputDir = ResolveDatasetPath(
            config, "datasets.cpp2ilOutput", Path.Combine(repoRoot, "extracted", "cpp2il", "output"));
        var icfAliases = LoadIcfAliases(config);
        var userAssemblies = LoadUserAssemblies(config, assembly);

        using var index = new Il2CppIndex(dbPath);
        var (methodSizes, pureNoops, expectedAddresses) =
            ContractVerifier.LoadMethodMetadata(gameAssemblyPath, index, fullType, assembly);
        var (methods, coverage) = NativeFacts.Validate(facts, fullType, expectedAddresses);
        var validatedExtra = extraFacts is not null ? ExtraNativeFacts.Validate(extraFacts) : null;

        var (compilation, syntaxTree, compileErrors) =
            CandidateCompiler.Compile(repoRoot, source, fullType, _logger, assembly, cpp2ilOutputDir);

        List<ExtraMethodFacts>? extraTargetMethods = null;
        if (validatedExtra is not null)
        {
            var genericTargetVas = index.GetAllGenericMethodVas(fullType);
            extraTargetMethods = validatedExtra.Where(m => genericTargetVas.Contains(m.Address)).ToList();
        }

        var (artifacts, unresolvedGenericExceptionMethods) = ArtifactScanner.Scan(
            source, syntaxTree, compilation, methodSizes, pureNoops, methods, extraTargetMethods, fullType);
        var contractMismatches = ContractVerifier.Verify(
            repoRoot, index, fullType, compilation, syntaxTree, assembly, cpp2ilOutputDir);
        var (semanticMismatches, semanticWarnings, requestedCalleeVas) = NativeFactsVerifier.Verify(
            index, fullType, methods, compilation, syntaxTree, expectedAddresses, validatedExtra, assembly, icfAliases,
            userAssemblies);

        List<long>? requestedExtraFacts = null;
        if (validatedExtra is null && compileErrors.Count == 0 && contractMismatches.Count == 0)
        {
            var requested = new HashSet<long>(requestedCalleeVas);
            if (unresolvedGenericExceptionMethods.Count > 0)
            {
                foreach (var va in index.GetGenericMethodVas(fullType, unresolvedGenericExceptionMethods))
                    requested.Add(va);
            }

            if (requested.Count > 0)
                requestedExtraFacts = requested.Order().ToList();
        }

        return new CheckResult(artifacts, compileErrors, contractMismatches, semanticMismatches, semanticWarnings,
            coverage, requestedExtraFacts);
    }

    internal static string ResolveDatasetPath(ResolvedConfig config, string key, string defaultPath)
    {
        if (config.TrySelect(key, out var node) && node is not null)
        {
            var configured = config.Bind<string>(key);
            if (!string.IsNullOrWhiteSpace(configured))
                return config.ResolvePath(configured);
        }

        return defaultPath;
    }

    private static IReadOnlyDictionary<string, HashSet<string>> LoadIcfAliases(ResolvedConfig config)
    {
        var map = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        if (!config.TrySelect("reconstruct.icfAliases", out var node) || node is null)
        {
            return map;
        }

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

    private static IReadOnlySet<string> LoadUserAssemblies(ResolvedConfig config, string targetAssembly)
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
