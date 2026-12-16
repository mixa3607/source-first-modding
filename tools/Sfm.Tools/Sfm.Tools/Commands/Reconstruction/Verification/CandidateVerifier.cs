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
        ExtraNativeFacts? extraFacts = null, string assembly = "Assembly-CSharp",
        string? backendOverride = null, string? managedDirOverride = null)
    {
        var config = _configService.Load(repoRoot, new ConfigLoadOptions(Tool: "reconstruct"));
        var backend = ResolveScriptingBackend(config, backendOverride);
        if (backend == "mono")
        {
            var managedDir = !string.IsNullOrWhiteSpace(managedDirOverride)
                ? Path.GetFullPath(managedDirOverride)
                : ResolveManagedDir(config, repoRoot);
            return CheckMono(repoRoot, managedDir, fullType, source, assembly);
        }

        return CheckIl2Cpp(repoRoot, config, fullType, source, facts, extraFacts, assembly);
    }

    internal static string ResolveScriptingBackend(ResolvedConfig config, string? overrideValue = null)
    {
        var raw = !string.IsNullOrWhiteSpace(overrideValue)
            ? overrideValue.Trim()
            : config.TrySelect("game.scriptingBackend", out var node) && node is not null
                ? (config.Bind<string>("game.scriptingBackend") ?? "il2cpp").Trim()
                : "il2cpp";
        return raw.ToLowerInvariant() switch
        {
            "il2cpp" => "il2cpp",
            "mono" => "mono",
            _ => throw new ConfigUsageException($"Unsupported game.scriptingBackend '{raw}' (expected 'il2cpp' or 'mono')."),
        };
    }

    internal static string ResolveManagedDir(ResolvedConfig config, string repoRoot)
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

    private CheckResult CheckMono(string repoRoot, string managedDir, string fullType, string source, string assembly)
    {
        var monoFacts = MonoCilFactExtractor.Extract(managedDir, assembly, fullType);
        var (compilation, syntaxTree, compileErrors) = CandidateCompiler.Compile(
            repoRoot, source, fullType, _logger, assembly, managedDir, allowUnsafe: monoFacts.TargetUsesUnsafe);

        var (artifacts, _) = ArtifactScanner.Scan(
            source,
            syntaxTree,
            compilation,
            monoFacts.MethodSizes,
            monoFacts.PureNoopMethods,
            targetFullType: fullType,
            allowUnsafe: monoFacts.TargetUsesUnsafe,
            extraObservedExceptions: monoFacts.ObservedExceptions,
            isMono: true);

        var contractMismatches = MonoContractVerifier.Verify(
            repoRoot, managedDir, monoFacts.TargetType, fullType, compilation, syntaxTree, assembly);

        var (semanticMismatches, semanticWarnings) = compileErrors.Count == 0
            ? MonoFactsVerifier.Verify(monoFacts, compilation, syntaxTree, assembly)
            : (new List<string>(), new List<string>());

        var coverage = new NativeCoverage(monoFacts.Methods.Count, monoFacts.Methods.Count, []);
        return new CheckResult(
            artifacts,
            compileErrors,
            contractMismatches,
            semanticMismatches,
            semanticWarnings,
            coverage);
    }

    private CheckResult CheckIl2Cpp(string repoRoot, ResolvedConfig config, string fullType, string source,
        NativeFacts? facts, ExtraNativeFacts? extraFacts, string assembly)
    {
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

        var allowUnsafe = TargetTypeUsesUnsafe(cpp2ilOutputDir, assembly, fullType) ||
                          NativeFactsUseUnsafe(methods, validatedExtra);
        var (compilation, syntaxTree, compileErrors) =
            CandidateCompiler.Compile(repoRoot, source, fullType, _logger, assembly, cpp2ilOutputDir,
                allowUnsafe: allowUnsafe);

        List<ExtraMethodFacts>? extraTargetMethods = null;
        if (validatedExtra is not null)
        {
            var genericTargetVas = index.GetAllGenericMethodVas(fullType);
            extraTargetMethods = validatedExtra.Where(m => genericTargetVas.Contains(m.Address)).ToList();
        }

        var (artifacts, unresolvedGenericExceptionMethods) = ArtifactScanner.Scan(
            source, syntaxTree, compilation, methodSizes, pureNoops, methods, extraTargetMethods, fullType,
            allowUnsafe: allowUnsafe);
        var contractMismatches = ContractVerifier.Verify(
            repoRoot, index, fullType, compilation, syntaxTree, assembly, cpp2ilOutputDir);
        List<string> semanticMismatches = [];
        List<string> semanticWarnings = [];
        List<long> requestedCalleeVas = [];
        if (compileErrors.Count == 0)
        {
            (semanticMismatches, semanticWarnings, requestedCalleeVas) = NativeFactsVerifier.Verify(
                index, fullType, methods, compilation, syntaxTree, expectedAddresses, validatedExtra, assembly, icfAliases,
                userAssemblies);
        }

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

    private static bool TargetTypeUsesUnsafe(string refDir, string assembly, string fullType)
    {
        var dllPath = Path.Combine(refDir, $"{assembly}.dll");
        if (!File.Exists(dllPath))
            return false;

        var module = AttributeContractVerifier.LoadReferenceModule(dllPath);
        var refType = AttributeContractVerifier.FindType(module, TypeNameHelper.ToMetadataName(fullType));
        return refType is not null && MonoCilFactExtractor.TypeTreeUsesUnsafe(refType);
    }

    private static readonly string[] UnsafeCalleePrefixes =
    [
        "Unity.Collections.LowLevel.Unsafe.UnsafeUtility$$MemCpy",
        "Unity.Collections.LowLevel.Unsafe.UnsafeUtility$$MemSet",
        "Unity.Collections.LowLevel.Unsafe.UnsafeUtility$$MemMove",
        "Unity.Collections.LowLevel.Unsafe.UnsafeUtility$$MemCmp",
        "Unity.Collections.LowLevel.Unsafe.UnsafeUtility$$MemClear",
        "Unity.Collections.LowLevel.Unsafe.UnsafeUtility$$Malloc",
        "Unity.Collections.LowLevel.Unsafe.UnsafeUtility$$Free",
        "Unity.Collections.LowLevel.Unsafe.UnsafeUtility$$AddressOf",
        "Unity.Collections.LowLevel.Unsafe.UnsafeUtility$$CopyStructureToPtr",
        "Unity.Collections.LowLevel.Unsafe.UnsafeUtility$$CopyPtrToStructure",
        "Unity.Collections.LowLevel.Unsafe.UnsafeUtility$$ReadArrayElement",
        "Unity.Collections.LowLevel.Unsafe.UnsafeUtility$$WriteArrayElement",
        "System.Runtime.CompilerServices.Unsafe$$AsPointer",
        "System.Runtime.CompilerServices.Unsafe$$CopyBlock",
        "System.Runtime.CompilerServices.Unsafe$$InitBlock",
    ];

    private static bool NativeFactsUseUnsafe(
        IReadOnlyList<NativeMethodFacts> methods,
        IReadOnlyList<ExtraMethodFacts>? extraFacts)
    {
        foreach (var method in methods)
        {
            if (HasUnsafeCallee(method.Callees))
                return true;
        }

        if (extraFacts is not null)
        {
            foreach (var extra in extraFacts)
            {
                if (HasUnsafeCallee(extra.Callees))
                    return true;
            }
        }

        return false;
    }

    private static bool HasUnsafeCallee(IReadOnlyList<string> callees)
    {
        foreach (var callee in callees)
        {
            foreach (var prefix in UnsafeCalleePrefixes)
            {
                if (callee.StartsWith(prefix, StringComparison.Ordinal))
                    return true;
            }
        }

        return false;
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
