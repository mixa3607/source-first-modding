using System.Diagnostics;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging;
using Sfm.Common.Services;
using Sfm.Tools.Services.Unity;
using Sfm.Tools.Services.Unity.Bootstrap;
using Sfm.Tools.Services.Unity.Shaders;

namespace Sfm.Tools.Commands.Unity;

internal sealed class UnityBootstrapService(
    UnityBootstrapConfigLoader configLoader,
    UnityProjectFixesService fixes,
    UnityXrSettingsService xrSettings,
    UnityAudioMixerParamRecoveryService audioMixerRecovery,
    UnityBootstrapProcessRunner processRunner,
    UnityPackageUnpacker packageUnpacker,
    UnityRebindService rebindService,
    UnityShaderOverrideStore shaderOverrideStore,
    UnityComputeOverrideStore computeOverrideStore,
    UnityCompileLogParser compileLogParser,
    ILogger<UnityBootstrapService> logger)
{
    private static readonly JsonSerializerOptions AsmdefJsonOptions = new()
    {
        WriteIndented = true,
        IndentSize = 4,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    private readonly UnityBootstrapConfigLoader _configLoader = configLoader;
    private readonly UnityProjectFixesService _fixes = fixes;
    private readonly UnityXrSettingsService _xrSettings = xrSettings;
    private readonly UnityAudioMixerParamRecoveryService _audioMixerRecovery = audioMixerRecovery;
    private readonly UnityBootstrapProcessRunner _processRunner = processRunner;
    private readonly UnityPackageUnpacker _packageUnpacker = packageUnpacker;
    private readonly UnityRebindService _rebindService = rebindService;
    private readonly UnityShaderOverrideStore _shaderOverrideStore = shaderOverrideStore;
    private readonly UnityComputeOverrideStore _computeOverrideStore = computeOverrideStore;
    private readonly UnityCompileLogParser _compileLogParser = compileLogParser;
    private readonly ILogger<UnityBootstrapService> _logger = logger;

    public async Task<BootstrapSummary> RunAsync(
        string? repoRootOrStartPath,
        IReadOnlyList<string> extraConfigFiles,
        string? phaseOverride,
        bool? dryRunOverride,
        string? targetDirOverride,
        bool clean,
        CancellationToken cancellationToken)
    {
        var sw = Stopwatch.StartNew();
        var config = _configLoader.Load(repoRootOrStartPath, extraConfigFiles, phaseOverride, dryRunOverride, targetDirOverride);
        var needsUnityPhase = ShouldRun(config.Phase, UnityBootstrapPhase.ResolvePackages) ||
                              ShouldRun(config.Phase, UnityBootstrapPhase.Rebind) ||
                              ShouldRun(config.Phase, UnityBootstrapPhase.VerifyCompile);

        string? unityExe = null;
        if (needsUnityPhase)
        {
            try
            {
                unityExe = await DetectUnityExeAsync(config, cancellationToken);
            }
            catch (Exception ex) when (config.DryRun && ex is not OperationCanceledException)
            {
                _logger.LogWarning("Unity executable not found during dry-run; continuing without Unity.exe ({Message})", ex.Message);
            }
        }

        var unityDataDir = unityExe is not null
            ? Path.GetFullPath(Path.Combine(Path.GetDirectoryName(unityExe)!, "Data"))
            : null;

        if (!Directory.Exists(config.TargetDir))
            throw new DirectoryNotFoundException($"Target Unity project directory does not exist: '{config.TargetDir}'.");

        BootstrapPrepareResult? prepare = null;
        BootstrapResolvePackagesResult? resolvePackages = null;
        BootstrapRebindPhaseResult? rebind = null;
        BootstrapCompileLogReport? verifyCompile = null;

        if (ShouldRun(config.Phase, UnityBootstrapPhase.Prepare))
            prepare = await RunPreparePhaseAsync(config, clean, cancellationToken);

        if (ShouldRun(config.Phase, UnityBootstrapPhase.ResolvePackages))
            resolvePackages = await RunResolvePackagesPhaseAsync(config, unityExe, cancellationToken);

        if (ShouldRun(config.Phase, UnityBootstrapPhase.Rebind))
            rebind = RunRebindPhase(config, unityDataDir);

        if (ShouldRun(config.Phase, UnityBootstrapPhase.VerifyCompile))
            verifyCompile = await RunVerifyCompilePhaseAsync(config, unityExe, cancellationToken);

        return new BootstrapSummary(
            TargetDir: config.TargetDir,
            Phase: UnityBootstrapConfigLoader.FormatPhase(config.Phase),
            DryRun: config.DryRun,
            UnityExe: unityExe,
            Prepare: prepare,
            ResolvePackages: resolvePackages,
            Rebind: rebind,
            VerifyCompile: verifyCompile,
            DurationMs: sw.ElapsedMilliseconds);
    }

    private static bool ShouldRun(UnityBootstrapPhase selected, UnityBootstrapPhase target) =>
        selected == UnityBootstrapPhase.All || selected == target;

    private static async Task<string> DetectUnityExeAsync(
        ResolvedUnityBootstrapConfig config,
        CancellationToken cancellationToken)
    {
        var raw = !string.IsNullOrWhiteSpace(config.UnityExe)
            ? config.UnityExe
            : Environment.GetEnvironmentVariable("UNITY_EXE")?.Trim();
        if (string.IsNullOrEmpty(raw))
        {
            throw new InvalidOperationException(
                $"Unity {config.UnityVersion} executable is not configured. Set unityProject.unityExe in game.local.yaml or UNITY_EXE.");
        }

        var resolved = await WslInterop.ResolveHostPathAsync(raw, cancellationToken);
        if (!File.Exists(resolved))
            throw new FileNotFoundException($"Unity executable not found: '{resolved}'.", resolved);

        return resolved;
    }

    private async Task<BootstrapPrepareResult> RunPreparePhaseAsync(
        ResolvedUnityBootstrapConfig config,
        bool clean,
        CancellationToken cancellationToken)
    {
        _logger.LogInformation("=== Phase 1: prepare ===");
        if (!Directory.Exists(config.ExportedProjectDir))
            throw new DirectoryNotFoundException($"ExportedProject directory not found: '{config.ExportedProjectDir}'.");

        var primarySrc = config.PrimaryAssembly is not null
            ? Path.Combine(config.PolishedRoot, config.PrimaryAssembly)
            : null;
        if (primarySrc is not null && !Directory.Exists(primarySrc))
            throw new DirectoryNotFoundException($"Polished primary assembly directory not found: '{primarySrc}'.");

        foreach (var ext in config.ExternalPlugins)
        {
            if (!File.Exists(ext.Source) && !Directory.Exists(ext.Source))
                throw new FileNotFoundException($"External plugin source missing: '{ext.Source}'.", ext.Source);
        }

        var excludeMatchers = UnityBootstrapGlob.CompileMatchers(config.ExcludeFiles);

        foreach (var sub in (string[])["Assets", "Packages", "ProjectSettings"])
        {
            var excludes = sub switch
            {
                "Assets" => config.ExcludeAssets,
                "Packages" when clean => ["packages-lock.json"],
                _ => [],
            };
            await _processRunner.SyncDirectoryAsync(
                Path.Combine(config.ExportedProjectDir, sub),
                Path.Combine(config.TargetDir, sub),
                config.DryRun,
                excludes,
                deleteExtraneous: clean,
                cancellationToken);
        }

        var templateExcludes = UnityProjectFixesService.GetTemplateExcludes(config.UnityVersion, config.Packages, config.ExportedProjectDir);
        await _processRunner.SyncDirectoryAsync(config.TemplateDir, config.TargetDir, config.DryRun, templateExcludes, deleteExtraneous: false, cancellationToken);
        if (!config.DryRun)
            UnityProjectFixesService.RemoveExcludedTemplateEntries(config.TargetDir, templateExcludes);
        UnityProjectFixesService.EnsureUnityScriptExecutable(config.TargetDir, config.DryRun);

        var (primaryCopied, primarySkipped) = primarySrc is not null
            ? _fixes.OverlayScripts(primarySrc, Path.Combine(config.TargetDir, config.PrimaryAssemblyDest.Replace('/', Path.DirectorySeparatorChar)), config.TargetDir, excludeMatchers, config.DryRun)
            : (0, 0);

        var localAssembliesInstalled = new List<string>(config.LocalAssemblies.Count);
        var localRebinds = new List<LocalAssemblyRebindReport>();
        foreach (var asm in config.LocalAssemblies)
        {
            var report = InstallLocalAssembly(config, asm, excludeMatchers);
            localAssembliesInstalled.Add(asm.Name);
            if (report is not null)
                localRebinds.Add(report);
        }

        var externalPluginsReplaced = new List<string>(config.ExternalPlugins.Count);
        foreach (var ext in config.ExternalPlugins)
        {
            _fixes.InstallExternalPlugin(config.TargetDir, config.ExportedProjectDir, ext, config.DryRun);
            externalPluginsReplaced.Add(ext.Dest);
        }

        var manifestResult = _fixes.PatchManifestJson(
            config.TargetDir, config.ExportedProjectDir, config.Packages, config.DryRun);

        var pluginsRemoved = config.RemovePlugins
            .Where(relDll => _fixes.RemovePluginAndMeta(config.TargetDir, relDll, config.DryRun))
            .ToList();

        if (!config.DryRun)
            _fixes.EnsureAssetMetas(config.TargetDir);

        var mixerSourceDirs = new List<string>();
        if (!string.IsNullOrWhiteSpace(config.DecompiledRoot))
            mixerSourceDirs.Add(config.DecompiledRoot);
        if (!string.IsNullOrWhiteSpace(config.PolishedRoot))
            mixerSourceDirs.Add(config.PolishedRoot);
        if (mixerSourceDirs.Count == 0)
            mixerSourceDirs.Add(Path.Combine(config.TargetDir, "Assets", "Scripts"));

        var audioMixerParams = _audioMixerRecovery.RecoverExposedParameterNames(
            config.TargetDir,
            mixerSourceDirs,
            config.Il2CppDatabasePath,
            config.DryRun);

        var xrFix = _xrSettings.EnsureXrEditorBuildSettings(config.TargetDir, config.DryRun);
        LogXrEditorSettingsFix("prepare", xrFix);

        return new BootstrapPrepareResult(
            PrimaryScriptsCopied: primaryCopied,
            PrimaryScriptsSkipped: primarySkipped,
            LocalAssembliesInstalled: localAssembliesInstalled,
            ExternalPluginsReplaced: externalPluginsReplaced,
            PackagesMerged: manifestResult.Configured,
            PluginsRemoved: pluginsRemoved,
            LocalRebinds: localRebinds,
            AudioMixerParams: audioMixerParams);
    }

    private LocalAssemblyRebindReport? InstallLocalAssembly(
        ResolvedUnityBootstrapConfig config,
        LocalAssemblySpec spec,
        IReadOnlyList<Regex> excludeMatchers)
    {
        var srcDir = !string.IsNullOrWhiteSpace(spec.SourceDir)
            ? spec.SourceDir
            : Path.Combine(config.PolishedRoot, spec.Name);
        if (!Directory.Exists(srcDir))
            throw new DirectoryNotFoundException($"Local assembly source directory not found for '{spec.Name}': '{srcDir}'.");

        var destRoot = Path.Combine(config.TargetDir, spec.DestDir.Replace('/', Path.DirectorySeparatorChar));
        _logger.LogInformation("Installing local assembly '{Name}' -> {DestDir}", spec.Name, spec.DestDir);

        if (!config.DryRun)
            Directory.CreateDirectory(destRoot);

        _fixes.OverlayScripts(srcDir, destRoot, config.TargetDir, excludeMatchers, config.DryRun);

        var srcAsmdefPath = Path.Combine(srcDir, $"{spec.Name}.asmdef");
        var asmdefPath = Path.Combine(destRoot, $"{spec.Name}.asmdef");
        if (spec.CreateAsmdef)
        {
            if (!File.Exists(srcAsmdefPath) && !config.DryRun)
            {
                var asmdefObj = new
                {
                    name = spec.Name,
                    rootNamespace = "",
                    references = spec.References ?? [],
                    includePlatforms = Array.Empty<string>(),
                    excludePlatforms = Array.Empty<string>(),
                    allowUnsafeCode = spec.AllowUnsafeCode,
                    overrideReferences = false,
                    precompiledReferences = Array.Empty<string>(),
                    autoReferenced = spec.AutoReferenced,
                    defineConstraints = Array.Empty<string>(),
                    versionDefines = Array.Empty<string>(),
                    noEngineReferences = false,
                };
                FileOps.WriteAllTextUtf8(asmdefPath, JsonSerializer.Serialize(asmdefObj, AsmdefJsonOptions) + "\n");
            }

            if (!config.DryRun)
                _fixes.WriteAsmdefMetaIfMissing(config.TargetDir, asmdefPath);
        }
        else if (!File.Exists(srcAsmdefPath) && !config.DryRun)
        {
            var relAsmdef = PathSafety.GetRelativeUnixPath(config.TargetDir, asmdefPath);
            UnityProjectFixesService.RemoveExcludedTemplateEntries(config.TargetDir, [relAsmdef, $"{relAsmdef}.meta"]);
        }

        if (string.IsNullOrWhiteSpace(spec.StubDll)) return null;
        var stubMeta = Path.Combine(config.TargetDir, $"{spec.StubDll}.meta".Replace('/', Path.DirectorySeparatorChar));
        if (!File.Exists(stubMeta) || (config.DryRun && !Directory.Exists(destRoot)))
            return null;

        var rebindResult = _rebindService.Rebind(CreateRebindOptions(
            config.TargetDir,
            config.DryRun,
            dllMetaPaths: [stubMeta],
            sourceDirs: [destRoot]));

        if (!spec.AllowUnresolved && rebindResult.ScriptsUnresolved > 0)
            throw new InvalidOperationException($"Local assembly rebind failed for '{spec.Name}' ({rebindResult.ScriptsUnresolved} unresolved reference(s)).");

        _fixes.RemovePluginAndMeta(config.TargetDir, spec.StubDll, config.DryRun);
        return new LocalAssemblyRebindReport(spec.Name, rebindResult);
    }

    private async Task<BootstrapResolvePackagesResult> RunResolvePackagesPhaseAsync(
        ResolvedUnityBootstrapConfig config,
        string? unityExe,
        CancellationToken cancellationToken)
    {
        _logger.LogInformation("=== Phase 2: resolve-packages (Unity batchmode compile #1) ===");
        var unityExitCode = await _processRunner.RunUnityCompileAsync(config.TargetDir, config.DryRun, unityExe, cancellationToken);
        UnityBootstrapProcessRunner.AssertNoUpmResolutionErrors(config.TargetDir, config.DryRun);

        var cacheDir = Path.Combine(config.TargetDir, "Library", "PackageCache");
        var packageCacheEntries = Directory.Exists(cacheDir)
            ? Directory.EnumerateFileSystemEntries(cacheDir).Count()
            : 0;
        var expectsPackageCache = UnityProjectFixesService.IsUnityVersionAtLeast(config.UnityVersion, 2018, 3) &&
            (config.Packages.Count > 0 || config.UnpackPackageResources.Count > 0 || config.RebindPlugins.Count > 0);
        if (!config.DryRun && expectsPackageCache && packageCacheEntries == 0)
        {
            throw new InvalidOperationException(
                $"Unity compile #1 did not populate '{cacheDir}'. Inspect '{Path.Combine(config.TargetDir, "Logs", "batch-compile.log")}'.");
        }

        _logger.LogInformation("Library/PackageCache populated with {Count} package(s).", packageCacheEntries);
        return new BootstrapResolvePackagesResult(unityExitCode, packageCacheEntries);
    }

    private BootstrapRebindPhaseResult RunRebindPhase(ResolvedUnityBootstrapConfig config, string? unityDataDir)
    {
        _logger.LogInformation("=== Phase 3: rebind (package resources + UPM plugins + shaders) ===");
        var unpackedResources = _packageUnpacker.UnpackConfiguredResources(config);

        if (config.DryRun && !Directory.Exists(Path.Combine(config.TargetDir, "Assets")))
        {
            _logger.LogInformation("Skipping rebind scan in dry-run (target Assets/ not yet synced).");
            return new BootstrapRebindPhaseResult(unpackedResources, null, null, [], []);
        }

        var resolvedUnityData = !string.IsNullOrEmpty(unityDataDir) && Directory.Exists(unityDataDir) ? unityDataDir : null;
        var strictMetas = new List<string>();
        var relaxedMetas = new List<string>();
        var activeDlls = new List<string>();

        foreach (var plugin in config.RebindPlugins)
        {
            var metaPath = Path.Combine(config.TargetDir, $"{plugin.Dll}.meta".Replace('/', Path.DirectorySeparatorChar));
            if (!File.Exists(metaPath)) continue;
            activeDlls.Add(plugin.Dll);
            (plugin.AllowUnresolved ? relaxedMetas : strictMetas).Add(metaPath);
        }

        ShaderOverlayResult? shaderOverlay = null;
        if (!string.IsNullOrWhiteSpace(config.ReconstructedShadersDir) && Directory.Exists(config.ReconstructedShadersDir))
        {
            var primaryRoot = !string.IsNullOrWhiteSpace(config.UnityDatabasePath)
                ? Path.GetDirectoryName(Path.GetFullPath(config.UnityDatabasePath))
                : null;
            shaderOverlay = _shaderOverrideStore.OverlayIntoProject(
                config.TargetDir,
                config.ReconstructedShadersDir,
                config.UnityDatabasePath,
                primaryRoot,
                config.DryRun);
            if (shaderOverlay.OverlaidCount > 0)
                _logger.LogInformation("Overlaid {Count} reconstructed shader(s) from '{Dir}'.", shaderOverlay.OverlaidCount, config.ReconstructedShadersDir);
            foreach (var unmatched in shaderOverlay.UnmatchedOverrides)
                _logger.LogWarning("Reconstructed shader override '{Shader}' did not match any .shader file under Assets/.", unmatched);
        }

        ComputeOverlayResult? computeOverlay = null;
        if (!string.IsNullOrWhiteSpace(config.ReconstructedShadersDir))
        {
            var computesDir = UnityComputeOverrideStore.ResolveComputesDirFromShaderOverrides(config.ReconstructedShadersDir);
            if (Directory.Exists(computesDir))
            {
                computeOverlay = _computeOverrideStore.OverlayIntoProject(
                    config.TargetDir,
                    computesDir,
                    config.UnityDatabasePath,
                    config.ExportedProjectDir,
                    config.DryRun);
                if (computeOverlay.OverlaidCount > 0)
                {
                    _logger.LogInformation(
                        "Overlaid {Count} reconstructed compute shader(s) from '{Dir}'.",
                        computeOverlay.OverlaidCount,
                        computesDir);
                }

                foreach (var unmatched in computeOverlay.UnmatchedOverrides)
                {
                    _logger.LogWarning(
                        "Reconstructed compute shader override '{Compute}' did not match any dummy ComputeShader .asset under Assets/.",
                        unmatched);
                }
            }
        }

        var dummyShaderDirs = config.RemapShaders ? ResolveExistingDirs(config.TargetDir, config.DummyShaderDirs) : [];
        var remapComputes = config.RemapComputes || (computeOverlay?.OverlaidCount > 0);
        var dummyComputeDirs = remapComputes ? ResolveExistingDirs(config.TargetDir, config.DummyComputeDirs) : [];
        var hasAssetRemaps = dummyShaderDirs.Count > 0 || remapComputes || config.RemapSprites;
        var runRelaxedOnly = strictMetas.Count == 0 && relaxedMetas.Count > 0;

        UnityRebindResult? primaryReport = null;
        if (strictMetas.Count > 0 || runRelaxedOnly || hasAssetRemaps)
        {
            primaryReport = _rebindService.Rebind(CreateRebindOptions(
                config.TargetDir,
                config.DryRun,
                dllMetaPaths: runRelaxedOnly ? relaxedMetas : strictMetas,
                unityDataDir: resolvedUnityData,
                dummyShaderDirs: dummyShaderDirs,
                dummyComputeDirs: dummyComputeDirs,
                remapComputes: remapComputes,
                remapSprites: config.RemapSprites));

            if (!runRelaxedOnly && primaryReport.ScriptsUnresolved > 0)
                throw new InvalidOperationException($"UPM plugin rebind failed ({primaryReport.ScriptsUnresolved} unresolved reference(s)).");
        }

        UnityRebindResult? relaxedReport = null;
        if (!runRelaxedOnly && relaxedMetas.Count > 0)
        {
            relaxedReport = _rebindService.Rebind(CreateRebindOptions(
                config.TargetDir,
                config.DryRun,
                dllMetaPaths: relaxedMetas,
                unityDataDir: resolvedUnityData));
        }

        var pluginsRemoved = activeDlls
            .Where(relDll => _fixes.RemovePluginAndMeta(config.TargetDir, relDll, config.DryRun))
            .ToList();

        var xrFix = _xrSettings.EnsureXrEditorBuildSettings(config.TargetDir, config.DryRun);
        LogXrEditorSettingsFix("rebind", xrFix);

        var shadowedResources = _fixes.FindShadowedResources(config.TargetDir);
        foreach (var shadow in shadowedResources)
        {
            _logger.LogWarning(
                "UPM package resource shadows Assets resource '{ResourcePath}': package='{PackagePath}', asset='{AssetPath}'",
                shadow.ResourcePath,
                shadow.PackagePath,
                shadow.AssetPath);
        }

        var overlaidSet = shaderOverlay is not null
            ? new HashSet<string>(shaderOverlay.OverlaidAssetPaths, StringComparer.OrdinalIgnoreCase)
            : null;
        var remainingDummyShaders = _shaderOverrideStore.FindRemainingDummyShaders(config.TargetDir)
            .Where(d => overlaidSet is null || !overlaidSet.Contains(d.AssetPath))
            .ToList();
        if (remainingDummyShaders.Count > 0)
        {
            _logger.LogInformation(
                "Remaining DummyShader stub(s) in Assets/: {Count} ({Names})",
                remainingDummyShaders.Count,
                string.Join(", ", remainingDummyShaders.Select(d => d.ShaderName)));
        }

        var overlaidComputeStems = computeOverlay is not null
            ? new HashSet<string>(
                computeOverlay.OverlaidAssetPaths.Select(p => Path.GetFileNameWithoutExtension(p)),
                StringComparer.OrdinalIgnoreCase)
            : null;
        var remainingDummyComputes = _computeOverrideStore.FindRemainingDummyComputes(config.TargetDir)
            .Where(d => overlaidComputeStems is null || !overlaidComputeStems.Contains(Path.GetFileNameWithoutExtension(d.AssetPath)))
            .ToList();
        if (remainingDummyComputes.Count > 0)
        {
            _logger.LogInformation(
                "Remaining dummy ComputeShader .asset file(s) in Assets/: {Count} ({Names})",
                remainingDummyComputes.Count,
                string.Join(", ", remainingDummyComputes.Select(d => d.ComputeName)));
        }

        return new BootstrapRebindPhaseResult(
            unpackedResources,
            primaryReport,
            relaxedReport,
            pluginsRemoved,
            shadowedResources,
            shaderOverlay,
            remainingDummyShaders,
            computeOverlay,
            remainingDummyComputes);
    }

    private async Task<BootstrapCompileLogReport> RunVerifyCompilePhaseAsync(
        ResolvedUnityBootstrapConfig config,
        string? unityExe,
        CancellationToken cancellationToken)
    {
        _logger.LogInformation("=== Phase 4: verify-compile (Unity batchmode compile #2) ===");
        var unityExitCode = await _processRunner.RunUnityCompileAsync(config.TargetDir, config.DryRun, unityExe, cancellationToken);
        if (config.DryRun)
            return new BootstrapCompileLogReport(0, 0, 0, []);

        var parsed = _compileLogParser.Parse(Path.Combine(config.TargetDir, "Logs", "batch-compile.log"));
        _logger.LogInformation("Final compile: unityExitCode={ExitCode}, errors={Errors}, warnings={Warnings}",
            unityExitCode, parsed.TotalErrors, parsed.TotalWarnings);

        return new BootstrapCompileLogReport(unityExitCode, parsed.TotalErrors, parsed.TotalWarnings, parsed.ErrorsByCode);
    }

    private static List<string> ResolveExistingDirs(string rootDir, IReadOnlyList<string> relativeDirs) =>
        relativeDirs
            .Select(d => Path.Combine(rootDir, d.Replace('/', Path.DirectorySeparatorChar)))
            .Where(Directory.Exists)
            .ToList();

    private static UnityRebindOptions CreateRebindOptions(
        string projectDir,
        bool dryRun,
        IReadOnlyList<string>? dllMetaPaths = null,
        IReadOnlyList<string>? sourceDirs = null,
        string? unityDataDir = null,
        IReadOnlyList<string>? dummyShaderDirs = null,
        IReadOnlyList<string>? dummyComputeDirs = null,
        bool? remapComputes = null,
        bool remapSprites = false) =>
        new(
            ProjectDir: projectDir,
            DllMetaPaths: dllMetaPaths ?? [],
            DllMetaDirs: [],
            ExcludeDlls: [],
            SourceDirs: sourceDirs ?? [],
            UnityDataDir: unityDataDir,
            RemapShaders: dummyShaderDirs is { Count: > 0 },
            DummyShaderDirs: dummyShaderDirs ?? [],
            RemapComputes: remapComputes ?? (dummyComputeDirs is { Count: > 0 }),
            DummyComputeDirs: dummyComputeDirs ?? [],
            DryRun: dryRun,
            RemapSprites: remapSprites);

    private void LogXrEditorSettingsFix(string phaseName, XrEditorSettingsFixResult fix)
    {
        if (fix.Warnings is { Count: > 0 })
        {
            foreach (var warning in fix.Warnings)
                _logger.LogWarning("XR EditorBuildSettings warning ({Phase}): {Warning}", phaseName, warning);
        }

        if (fix.GeneralSettingsUpgraded == 0 &&
            fix.OpenXrPackageSettingsCreated == 0 &&
            fix.EditorBuildSettingsEntriesAdded == 0)
        {
            return;
        }

        _logger.LogInformation(
            "XR EditorBuildSettings repair ({Phase}): generalSettingsUpgraded={Upgraded}, openXrPackageSettingsCreated={OpenXrCreated}, configObjectsAdded={ConfigObjectsAdded}",
            phaseName,
            fix.GeneralSettingsUpgraded,
            fix.OpenXrPackageSettingsCreated,
            fix.EditorBuildSettingsEntriesAdded);
    }
}
