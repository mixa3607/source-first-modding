using System.Diagnostics;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using CliWrap;
using CliWrap.Buffered;
using JetBrains.Annotations;
using Microsoft.Extensions.Logging;
using Sfm.Tools.Services;
using Sfm.Tools.Services.Unity;
using Sfm.Tools.Services.Unity.Bootstrap;

namespace Sfm.Tools.Commands.Unity;

[UsedImplicitly(ImplicitUseTargetFlags.WithMembers)]
internal sealed record BootstrapRebindReport(
    string Label,
    int ExitCode,
    object Summary);

[UsedImplicitly(ImplicitUseTargetFlags.WithMembers)]
internal sealed record BootstrapPrepareResult(
    int PrimaryScriptsCopied,
    int PrimaryScriptsSkipped,
    List<string> LocalAssembliesInstalled,
    List<string> ExternalPluginsReplaced,
    int PackagesMerged,
    List<string> PluginsRemoved,
    bool UrpProjectSettingsCreated,
    bool RgbmLightmapSettingsPatched,
    int OggMetasQualityFixed,
    int CaseCollisionsResolved,
    List<CaseCollisionRemap> CaseCollisions,
    bool SpritePackageAdded,
    List<BootstrapRebindReport> LocalRebinds);

[UsedImplicitly(ImplicitUseTargetFlags.WithMembers)]
internal sealed record BootstrapResolvePackagesResult(
    int UnityExitCode,
    int PackageCacheEntries);

[UsedImplicitly(ImplicitUseTargetFlags.WithMembers)]
internal sealed record BootstrapRebindPhaseResult(
    List<UnpackUnityPackageResult> UnpackedResources,
    BootstrapRebindReport Report,
    BootstrapRebindReport? RelaxedReport,
    List<string> PluginsRemoved,
    BootstrapRebindReport? SerializeRefFix);

[UsedImplicitly(ImplicitUseTargetFlags.WithMembers)]
internal sealed record BootstrapCompileLogReport(
    int UnityExitCode,
    int Errors,
    int Warnings,
    List<UnityLogError> SampleErrors);

[UsedImplicitly(ImplicitUseTargetFlags.WithMembers)]
internal sealed record BootstrapSummary(
    string TargetDir,
    string Phase,
    bool DryRun,
    string? UnityExe,
    BootstrapPrepareResult? Prepare,
    BootstrapResolvePackagesResult? ResolvePackages,
    BootstrapRebindPhaseResult? Rebind,
    BootstrapCompileLogReport? VerifyCompile,
    long DurationMs);

internal sealed class UnityBootstrapService(
    IUnityBootstrapConfigLoader configLoader,
    IUnityProjectFixesService fixes,
    IUnityCaseCollisionPlanner caseCollisionPlanner,
    IUnityPackageUnpacker packageUnpacker,
    UnityRebindService rebindService,
    UnitySerializeRefFixService serializeRefFixService,
    IUnityCompileLogParser compileLogParser,
    ILogger<UnityBootstrapService> logger)
{
    private static readonly JsonSerializerOptions AsmdefJsonOptions = new()
    {
        WriteIndented = true,
        IndentSize = 4,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    private readonly IUnityBootstrapConfigLoader _configLoader = configLoader;
    private readonly IUnityProjectFixesService _fixes = fixes;
    private readonly IUnityCaseCollisionPlanner _caseCollisionPlanner = caseCollisionPlanner;
    private readonly IUnityPackageUnpacker _packageUnpacker = packageUnpacker;
    private readonly UnityRebindService _rebindService = rebindService;
    private readonly UnitySerializeRefFixService _serializeRefFixService = serializeRefFixService;
    private readonly IUnityCompileLogParser _compileLogParser = compileLogParser;
    private readonly ILogger<UnityBootstrapService> _logger = logger;

    public async Task<BootstrapSummary> RunAsync(
        string? repoRootOrStartPath,
        IReadOnlyList<string> extraConfigFiles,
        string? phaseOverride,
        bool? dryRunOverride,
        string? targetDirOverride,
        CancellationToken cancellationToken)
    {
        var config = _configLoader.Load(
            repoRootOrStartPath,
            extraConfigFiles,
            phaseOverride,
            dryRunOverride,
            targetDirOverride);

        return await RunWithConfigAsync(config, cancellationToken);
    }

    public async Task<BootstrapSummary> RunWithConfigAsync(
        ResolvedUnityBootstrapConfig config,
        CancellationToken cancellationToken)
    {
        var sw = Stopwatch.StartNew();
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
            catch (Exception ex) when (config.DryRun)
            {
                _logger.LogWarning(
                    "Unity executable not found during dry-run; continuing without Unity.exe ({Message})",
                    ex.Message);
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
            prepare = await RunPreparePhaseAsync(config, cancellationToken);

        if (ShouldRun(config.Phase, UnityBootstrapPhase.ResolvePackages))
            resolvePackages = await RunResolvePackagesPhaseAsync(config, unityExe, cancellationToken);

        if (ShouldRun(config.Phase, UnityBootstrapPhase.Rebind))
            rebind = RunRebindPhase(config, unityDataDir);

        if (ShouldRun(config.Phase, UnityBootstrapPhase.VerifyCompile))
            verifyCompile = await RunVerifyCompilePhaseAsync(config, unityExe, cancellationToken);

        sw.Stop();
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

    public static async Task<string> DetectUnityExeAsync(
        ResolvedUnityBootstrapConfig config,
        CancellationToken cancellationToken)
    {
        if (!string.IsNullOrWhiteSpace(config.UnityExe))
        {
            var resolved = await ToWslPathIfWindowsAsync(config.UnityExe, cancellationToken);
            if (!File.Exists(resolved))
                throw new FileNotFoundException($"Configured unityProject.unityExe not found: '{resolved}'.", resolved);
            return resolved;
        }

        var envUnityExe = Environment.GetEnvironmentVariable("UNITY_EXE")?.Trim();
        if (!string.IsNullOrEmpty(envUnityExe))
        {
            var resolved = await ToWslPathIfWindowsAsync(envUnityExe, cancellationToken);
            if (!File.Exists(resolved))
                throw new FileNotFoundException($"UNITY_EXE environment variable points to a missing file: '{resolved}'.", resolved);
            return resolved;
        }

        throw new InvalidOperationException(
            $"Unity {config.UnityVersion} executable is not configured. Set unityProject.unityExe in game.local.yaml or UNITY_EXE.");
    }

    private static bool ShouldRun(UnityBootstrapPhase selected, UnityBootstrapPhase target) =>
        selected == UnityBootstrapPhase.All || selected == target;

    private async Task<BootstrapPrepareResult> RunPreparePhaseAsync(
        ResolvedUnityBootstrapConfig config,
        CancellationToken cancellationToken)
    {
        _logger.LogInformation("=== Phase 1: prepare ===");
        if (!Directory.Exists(config.ExportedProjectDir))
            throw new DirectoryNotFoundException($"ExportedProject directory not found: '{config.ExportedProjectDir}'.");

        var primarySrc = config.PrimaryAssembly is not null
            ? Path.Combine(config.LoweredRoot, config.PrimaryAssembly)
            : null;
        if (primarySrc is not null && !Directory.Exists(primarySrc))
            throw new DirectoryNotFoundException($"Lowered primary assembly directory not found: '{primarySrc}'.");

        foreach (var ext in config.ExternalPlugins)
        {
            if (!File.Exists(ext.Source))
            {
                throw new FileNotFoundException(
                    $"External plugin source missing: '{ext.Source}'. Run ./vendor/unity-plugins/fetch.sh first.",
                    ext.Source);
            }
        }

        var excludeMatchers = UnityBootstrapGlob.CompileMatchers(config.ExcludeFiles);
        var excludeAssetsMatchers = UnityBootstrapGlob.CompileMatchers(config.ExcludeAssets);
        var assetsSrcDir = Path.Combine(config.ExportedProjectDir, "Assets");
        var assetsCasePlan = _caseCollisionPlanner.PlanRemaps(assetsSrcDir, excludeAssetsMatchers);

        foreach (var sub in (string[])["Assets", "Packages", "ProjectSettings"])
        {
            IReadOnlyList<string> excludes = sub == "Assets"
                ? [.. config.ExcludeAssets, .. assetsCasePlan.RsyncExcludes]
                : [];
            await SyncDirectoryAsync(
                Path.Combine(config.ExportedProjectDir, sub),
                Path.Combine(config.TargetDir, sub),
                config.DryRun,
                excludes,
                cancellationToken);
        }

        var caseCollisionsResolved = _caseCollisionPlanner.ApplyRemaps(
            assetsSrcDir,
            Path.Combine(config.TargetDir, "Assets"),
            assetsCasePlan.Remaps,
            config.DryRun);
        if (caseCollisionsResolved > 0)
        {
            _logger.LogInformation(
                "Disambiguated {Count} case-colliding Asset(s) with preserved .meta GUIDs",
                caseCollisionsResolved);
            foreach (var remap in assetsCasePlan.Remaps)
            {
                if (remap.InResources)
                {
                    _logger.LogWarning(
                        "Case collision inside Resources/: {Src} -> {Dest} (verify Resources.Load path)",
                        remap.SrcRel,
                        remap.DestRel);
                }
            }
        }

        await SyncDirectoryAsync(config.TemplateDir, config.TargetDir, config.DryRun, [], cancellationToken);
        var unitySh = Path.Combine(config.TargetDir, "Tools", "unity.sh");
        if (!config.DryRun && OperatingSystem.IsLinux() && File.Exists(unitySh))
        {
            try
            {
                File.SetUnixFileMode(
                    unitySh,
                    UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute |
                    UnixFileMode.GroupRead | UnixFileMode.GroupExecute |
                    UnixFileMode.OtherRead | UnixFileMode.OtherExecute);
            }
            catch
            {
                // Best-effort chmod (NTFS/drvfs mounts may ignore POSIX mode bits).
            }
        }

        var urpProjectSettingsCreated = false;
        if (config.UrpMaterialVersion is { } urpVer)
        {
            urpProjectSettingsCreated = _fixes.EnsureUrpProjectSettings(config.TargetDir, urpVer, config.DryRun);
            if (urpProjectSettingsCreated)
            {
                _logger.LogInformation(
                    "Wrote ProjectSettings/URPProjectSettings.asset (m_LastMaterialVersion: {Version})",
                    urpVer);
            }
            else
            {
                _logger.LogInformation("ProjectSettings/URPProjectSettings.asset already present; preserving existing file.");
            }
        }

        var assetScan = _fixes.ScanAndFixAssetTree(config.TargetDir, config.DryRun, config.ExportedProjectDir);
        var rgbmResult = _fixes.PatchProjectSettingsForRgbmLightmaps(
            config.TargetDir,
            config.DryRun,
            assetScan.RgbmDetected,
            config.ExportedProjectDir);
        if (rgbmResult.Patched)
        {
            _logger.LogInformation(
                "Detected RGBM lightmaps; patched ProjectSettings/ProjectSettings.asset (Standalone lightmap encoding = Normal).");
        }
        else if (rgbmResult.RgbmDetected)
        {
            _logger.LogInformation(
                "Detected RGBM lightmaps; ProjectSettings/ProjectSettings.asset already configures lightmap encoding.");
        }

        _logger.LogInformation("Updated quality: 0 -> 0.75 in {Count} .ogg.meta file(s)", assetScan.OggMetasQualityFixed);

        var primaryScriptsCopied = 0;
        var primaryScriptsSkipped = 0;
        if (primarySrc is not null && config.PrimaryAssembly is not null)
        {
            var primaryDest = PathSafety.ResolveWithin(config.TargetDir, config.PrimaryAssemblyDest);
            var primaryCasePlan = _caseCollisionPlanner.PlanRemaps(primarySrc, excludeMatchers);
            var primaryRemapMap = primaryCasePlan.Remaps.ToDictionary(r => r.SrcRel, r => r.DestRel, StringComparer.Ordinal);
            foreach (var srcFile in Directory.EnumerateFiles(primarySrc, "*", SearchOption.AllDirectories))
            {
                var rel = PathSafety.GetRelativeUnixPath(primarySrc, srcFile);
                if (UnityBootstrapGlob.IsExcluded(rel, excludeMatchers))
                {
                    primaryScriptsSkipped++;
                    continue;
                }

                var destRel = primaryRemapMap.GetValueOrDefault(rel, rel);
                var destFile = Path.Combine(primaryDest, destRel.Replace('/', Path.DirectorySeparatorChar));
                if (!config.DryRun)
                    _caseCollisionPlanner.CopyFileIfChanged(srcFile, destFile);
                primaryScriptsCopied++;
            }

            _logger.LogInformation(
                "Overlayed {Assembly}: copied={Copied}, skipped={Skipped}",
                config.PrimaryAssembly,
                primaryScriptsCopied,
                primaryScriptsSkipped);
        }
        else
        {
            _logger.LogInformation("No primaryAssembly configured; skipping primary assembly overlay.");
        }

        var localAssembliesInstalled = new List<string>(config.LocalAssemblies.Count);
        var localRebinds = new List<BootstrapRebindReport>();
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
            var destPath = PathSafety.ResolveWithin(config.TargetDir, ext.Dest);
            var metaPath = $"{destPath}.meta";
            var fallbackMeta = PathSafety.ResolveWithin(config.ExportedProjectDir, $"{ext.Dest}.meta");
            if (ext.PreserveMeta && !File.Exists(metaPath) && !(config.DryRun && File.Exists(fallbackMeta)))
                throw new FileNotFoundException($"Expected existing meta file to preserve GUID: '{metaPath}'.", metaPath);

            if (!config.DryRun)
            {
                var parent = Path.GetDirectoryName(destPath);
                if (!string.IsNullOrEmpty(parent))
                    Directory.CreateDirectory(parent);
                File.Copy(ext.Source, destPath, overwrite: true);
            }

            externalPluginsReplaced.Add(ext.Dest);
            _logger.LogInformation("Replaced external plugin {Dest} from {Source}", ext.Dest, ext.Source);
        }

        IReadOnlyDictionary<string, string>? ensureIfMissing = assetScan.SpritesDetected
            ? new Dictionary<string, string>(StringComparer.Ordinal)
            {
                [UnityProjectFixesService.SpritePackageName] = UnityProjectFixesService.SpritePackageVersion,
            }
            : null;
        var manifestResult = _fixes.PatchManifestJson(
            config.TargetDir,
            config.ExportedProjectDir,
            config.Packages,
            config.DryRun,
            ensureIfMissing);
        var spritePackageAdded = manifestResult.AddedMissing.Contains(UnityProjectFixesService.SpritePackageName);
        _logger.LogInformation(
            "Patched Packages/manifest.json ({Configured} configured, {Updated} updated)",
            manifestResult.Configured,
            manifestResult.Updated);
        if (spritePackageAdded)
        {
            _logger.LogInformation(
                "Detected Sprite assets; added {Package}@{Version} to Packages/manifest.json",
                UnityProjectFixesService.SpritePackageName,
                UnityProjectFixesService.SpritePackageVersion);
        }

        var pluginsRemoved = new List<string>();
        foreach (var relDll in config.RemovePlugins)
        {
            if (_fixes.RemovePluginAndMeta(config.TargetDir, relDll, config.DryRun))
                pluginsRemoved.Add(relDll);
        }

        _logger.LogInformation("Removed {Count} zero-ref stub plugin(s)", pluginsRemoved.Count);

        return new BootstrapPrepareResult(
            PrimaryScriptsCopied: primaryScriptsCopied,
            PrimaryScriptsSkipped: primaryScriptsSkipped,
            LocalAssembliesInstalled: localAssembliesInstalled,
            ExternalPluginsReplaced: externalPluginsReplaced,
            PackagesMerged: manifestResult.Configured,
            PluginsRemoved: pluginsRemoved,
            UrpProjectSettingsCreated: urpProjectSettingsCreated,
            RgbmLightmapSettingsPatched: rgbmResult.Patched,
            OggMetasQualityFixed: assetScan.OggMetasQualityFixed,
            CaseCollisionsResolved: caseCollisionsResolved,
            CaseCollisions: assetsCasePlan.Remaps,
            SpritePackageAdded: spritePackageAdded,
            LocalRebinds: localRebinds);
    }

    private BootstrapRebindReport? InstallLocalAssembly(
        ResolvedUnityBootstrapConfig config,
        LocalAssemblySpec spec,
        IReadOnlyList<System.Text.RegularExpressions.Regex> excludeMatchers)
    {
        var srcDir = spec.SourceDir is not null
            ? Path.GetFullPath(spec.SourceDir, config.RepoRoot)
            : Path.Combine(config.LoweredRoot, spec.Name);
        if (!Directory.Exists(srcDir))
            throw new DirectoryNotFoundException($"Local assembly source directory not found for '{spec.Name}': '{srcDir}'.");

        var destRoot = PathSafety.ResolveWithin(config.TargetDir, spec.DestDir);
        _logger.LogInformation("Installing local assembly '{Name}' -> {DestDir}", spec.Name, spec.DestDir);

        if (!config.DryRun)
        {
            Directory.CreateDirectory(destRoot);
            _fixes.EnsureFolderMetaTree(config.TargetDir, destRoot, dryRun: false);
        }

        var localCasePlan = _caseCollisionPlanner.PlanRemaps(srcDir, excludeMatchers);
        var localRemapMap = localCasePlan.Remaps.ToDictionary(r => r.SrcRel, r => r.DestRel, StringComparer.Ordinal);

        var copied = 0;
        foreach (var srcFile in Directory.EnumerateFiles(srcDir, "*", SearchOption.AllDirectories))
        {
            var rel = PathSafety.GetRelativeUnixPath(srcDir, srcFile);
            if (UnityBootstrapGlob.IsExcluded(rel, excludeMatchers))
                continue;

            var destRel = localRemapMap.GetValueOrDefault(rel, rel);
            var destFile = Path.Combine(destRoot, destRel.Replace('/', Path.DirectorySeparatorChar));
            if (!config.DryRun)
            {
                var destParent = Path.GetDirectoryName(destFile);
                if (!string.IsNullOrEmpty(destParent))
                {
                    Directory.CreateDirectory(destParent);
                    _fixes.EnsureFolderMetaTree(config.TargetDir, destParent, dryRun: false);
                }

                _caseCollisionPlanner.CopyFileIfChanged(srcFile, destFile);
                if (rel.EndsWith(".cs", StringComparison.Ordinal))
                    _fixes.WriteCsMetaIfMissing(config.TargetDir, destFile);
            }

            copied++;
        }

        var asmdefPath = Path.Combine(destRoot, $"{spec.Name}.asmdef");
        var sourceProvidesAsmdef = File.Exists(Path.Combine(srcDir, $"{spec.Name}.asmdef"));
        if (!sourceProvidesAsmdef && !config.DryRun)
        {
            var asmdefObj = new
            {
                name = spec.Name,
                rootNamespace = "",
                references = spec.References,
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

        _logger.LogInformation(
            "  Copied {Count} file(s) and {Action} {Name}.asmdef",
            copied,
            sourceProvidesAsmdef ? "preserved" : "wrote",
            spec.Name);

        if (spec.StubDll is null) return null;
        var stubMeta = PathSafety.ResolveWithin(config.TargetDir, $"{spec.StubDll}.meta");
        if (!File.Exists(stubMeta))
        {
            _logger.LogInformation("  Stub {StubDll}.meta already absent; skipping local rebind.", spec.StubDll);
            return null;
        }

        var rebindResult = _rebindService.Rebind(new UnityRebindOptions(
            ProjectDir: config.TargetDir,
            DllMetaPaths: [stubMeta],
            DllMetaDirs: [],
            ExcludeDlls: [],
            SourceDirs: [destRoot],
            UnityDataDir: null,
            RemapShaders: false,
            DummyShaderDirs: [],
            RemapComputes: false,
            DummyComputeDirs: [],
            DedupDummyShaders: false,
            DryRun: config.DryRun));

        var failOnUnresolved = !spec.AllowUnresolved;
        var exitCode = failOnUnresolved && rebindResult.ScriptsUnresolved > 0 ? 1 : 0;
        if (exitCode != 0)
        {
            throw new InvalidOperationException(
                $"Local assembly rebind failed for '{spec.Name}' ({rebindResult.ScriptsUnresolved} unresolved reference(s)).");
        }

        _fixes.RemovePluginAndMeta(config.TargetDir, spec.StubDll, config.DryRun);
        _logger.LogInformation(
            "  Rebound and removed stub {StubDll}: remapped={Remapped}, unresolved={Unresolved}",
            spec.StubDll,
            rebindResult.ScriptsRemapped,
            rebindResult.ScriptsUnresolved);

        return new BootstrapRebindReport($"local:{spec.Name}", exitCode, rebindResult);
    }

    private async Task<BootstrapResolvePackagesResult> RunResolvePackagesPhaseAsync(
        ResolvedUnityBootstrapConfig config,
        string? unityExe,
        CancellationToken cancellationToken)
    {
        _logger.LogInformation("=== Phase 2: resolve-packages (Unity batchmode compile #1) ===");
        var unityExitCode = await RunUnityCompileAsync(config.TargetDir, config.DryRun, unityExe, cancellationToken);
        _logger.LogInformation(
            "Unity compile #1 exited with code {ExitCode} (stub DLLs may remain until Phase 3).",
            unityExitCode);

        AssertNoUpmResolutionErrors(config.TargetDir, config.DryRun);

        var cacheDir = Path.Combine(config.TargetDir, "Library", "PackageCache");
        var packageCacheEntries = Directory.Exists(cacheDir)
            ? Directory.EnumerateFileSystemEntries(cacheDir).Count()
            : 0;
        if (!config.DryRun && packageCacheEntries == 0)
        {
            throw new InvalidOperationException(
                $"Unity compile #1 did not populate '{cacheDir}'. Inspect '{Path.Combine(config.TargetDir, "Logs", "batch-compile.log")}'.");
        }

        _logger.LogInformation("Library/PackageCache populated with {Count} package(s).", packageCacheEntries);
        return new BootstrapResolvePackagesResult(unityExitCode, packageCacheEntries);
    }

    private BootstrapRebindPhaseResult RunRebindPhase(
        ResolvedUnityBootstrapConfig config,
        string? unityDataDir)
    {
        _logger.LogInformation("=== Phase 3: rebind (package resources + UPM plugins + shaders) ===");
        var unpackedResources = _packageUnpacker.UnpackConfiguredResources(config, _logger);

        var resolvedUnityData = !string.IsNullOrEmpty(unityDataDir) && Directory.Exists(unityDataDir)
            ? unityDataDir
            : null;

        var strictMetas = new List<string>();
        var relaxedMetas = new List<string>();
        var activeDlls = new List<string>();
        foreach (var plugin in config.RebindPlugins)
        {
            var metaPath = PathSafety.ResolveWithin(config.TargetDir, $"{plugin.Dll}.meta");
            if (File.Exists(metaPath))
            {
                activeDlls.Add(plugin.Dll);
                if (plugin.AllowUnresolved) relaxedMetas.Add(metaPath);
                else strictMetas.Add(metaPath);
            }
            else
            {
                _logger.LogInformation("  Skipping absent plugin meta: {Dll}.meta", plugin.Dll);
            }
        }

        var dummyShaderDirs = new List<string>();
        if (config.RemapShaders)
        {
            foreach (var dir in config.DummyShaderDirs)
            {
                var fullDir = PathSafety.ResolveWithin(config.TargetDir, dir);
                if (Directory.Exists(fullDir))
                    dummyShaderDirs.Add(fullDir);
            }
        }

        var dummyComputeDirs = new List<string>();
        if (config.RemapComputes)
        {
            foreach (var dir in config.DummyComputeDirs)
            {
                var fullDir = PathSafety.ResolveWithin(config.TargetDir, dir);
                if (Directory.Exists(fullDir))
                    dummyComputeDirs.Add(fullDir);
            }
        }

        var hasAssetRemaps = dummyShaderDirs.Count > 0 || config.DedupDummyShaders || dummyComputeDirs.Count > 0;
        var runRelaxedOnly = strictMetas.Count == 0 && relaxedMetas.Count > 0;
        var hasPrimaryTargets = strictMetas.Count > 0 || runRelaxedOnly || hasAssetRemaps;

        BootstrapRebindReport report;
        if (!hasPrimaryTargets)
        {
            _logger.LogInformation("No UPM plugin metas or asset remaps to apply; skipping primary rebind.");
            report = new BootstrapRebindReport("upm-plugins", 0, new { skipped = true });
        }
        else
        {
            var primaryResult = _rebindService.Rebind(new UnityRebindOptions(
                ProjectDir: config.TargetDir,
                DllMetaPaths: runRelaxedOnly ? relaxedMetas : strictMetas,
                DllMetaDirs: [],
                ExcludeDlls: [],
                SourceDirs: [],
                UnityDataDir: resolvedUnityData,
                RemapShaders: dummyShaderDirs.Count > 0,
                DummyShaderDirs: dummyShaderDirs,
                RemapComputes: dummyComputeDirs.Count > 0,
                DummyComputeDirs: dummyComputeDirs,
                DedupDummyShaders: config.DedupDummyShaders,
                DryRun: config.DryRun));

            var exitCode = !runRelaxedOnly && primaryResult.ScriptsUnresolved > 0 ? 1 : 0;
            _logger.LogInformation(
                "UPM rebind finished (exit {ExitCode}): scripts={Remapped}, unresolved={Unresolved}, shaders={Shaders}",
                exitCode,
                primaryResult.ScriptsRemapped,
                primaryResult.ScriptsUnresolved,
                primaryResult.ShadersRemapped);
            if (exitCode != 0)
            {
                throw new InvalidOperationException(
                    $"UPM plugin rebind failed ({primaryResult.ScriptsUnresolved} unresolved reference(s)).");
            }

            report = new BootstrapRebindReport("upm-plugins", exitCode, primaryResult);
        }

        BootstrapRebindReport? relaxedReport = null;
        if (!runRelaxedOnly && relaxedMetas.Count > 0)
        {
            var relaxedResult = _rebindService.Rebind(new UnityRebindOptions(
                ProjectDir: config.TargetDir,
                DllMetaPaths: relaxedMetas,
                DllMetaDirs: [],
                ExcludeDlls: [],
                SourceDirs: [],
                UnityDataDir: resolvedUnityData,
                RemapShaders: false,
                DummyShaderDirs: [],
                RemapComputes: false,
                DummyComputeDirs: [],
                DedupDummyShaders: false,
                DryRun: config.DryRun));

            _logger.LogInformation(
                "Relaxed UPM rebind finished: scripts={Remapped}, unresolved={Unresolved}",
                relaxedResult.ScriptsRemapped,
                relaxedResult.ScriptsUnresolved);
            relaxedReport = new BootstrapRebindReport("upm-plugins-relaxed", 0, relaxedResult);
        }

        var pluginsRemoved = new List<string>();
        foreach (var relDll in activeDlls)
        {
            if (_fixes.RemovePluginAndMeta(config.TargetDir, relDll, config.DryRun))
                pluginsRemoved.Add(relDll);
        }

        _logger.LogInformation("Removed {Count} rebound UPM stub plugin(s)", pluginsRemoved.Count);

        BootstrapRebindReport? serializeRefFix = null;
        if (config.FixSerializeRefV1)
        {
            var fixResult = _serializeRefFixService.Fix(new UnitySerializeRefFixOptions(config.TargetDir, config.DryRun));
            _logger.LogInformation(
                "SerializeReference v1 fix finished: filesModified={Modified}, blocksConverted={Blocks}",
                fixResult.FilesModified,
                fixResult.BlocksConverted);
            serializeRefFix = new BootstrapRebindReport("fix-serialize-refs", 0, fixResult);
        }

        return new BootstrapRebindPhaseResult(
            UnpackedResources: unpackedResources,
            Report: report,
            RelaxedReport: relaxedReport,
            PluginsRemoved: pluginsRemoved,
            SerializeRefFix: serializeRefFix);
    }

    private async Task<BootstrapCompileLogReport> RunVerifyCompilePhaseAsync(
        ResolvedUnityBootstrapConfig config,
        string? unityExe,
        CancellationToken cancellationToken)
    {
        _logger.LogInformation("=== Phase 4: verify-compile (Unity batchmode compile #2) ===");
        var unityExitCode = await RunUnityCompileAsync(config.TargetDir, config.DryRun, unityExe, cancellationToken);
        if (config.DryRun)
            return new BootstrapCompileLogReport(0, 0, 0, []);

        var logPath = Path.Combine(config.TargetDir, "Logs", "batch-compile.log");
        var parsed = _compileLogParser.Parse(logPath);
        _logger.LogInformation(
            "Final compile: unityExitCode={ExitCode}, errors={Errors}, warnings={Warnings}",
            unityExitCode,
            parsed.TotalErrors,
            parsed.TotalWarnings);

        return new BootstrapCompileLogReport(
            UnityExitCode: unityExitCode,
            Errors: parsed.TotalErrors,
            Warnings: parsed.TotalWarnings,
            SampleErrors: parsed.ErrorsByCode);
    }

    private async Task SyncDirectoryAsync(
        string src,
        string dest,
        bool dryRun,
        IReadOnlyList<string> excludes,
        CancellationToken cancellationToken)
    {
        _logger.LogInformation("Syncing {Src} -> {Dest}", src, dest);
        if (dryRun) return;
        Directory.CreateDirectory(dest);

        var args = new List<string>(excludes.Count + 4) { "-rlt", "--exclude=.git" };
        foreach (var pattern in excludes)
            args.Add($"--exclude={pattern}");
        args.Add($"{src.TrimEnd('/')}/");
        args.Add($"{dest.TrimEnd('/')}/");

        var result = await Cli.Wrap("rsync")
            .WithArguments(args)
            .WithValidation(CommandResultValidation.None)
            .ExecuteBufferedAsync(Encoding.UTF8, Encoding.UTF8, cancellationToken);

        if (result.ExitCode != 0)
        {
            var output = !string.IsNullOrWhiteSpace(result.StandardError)
                ? result.StandardError.Trim()
                : result.StandardOutput.Trim();
            throw new InvalidOperationException($"rsync failed (exit {result.ExitCode}): {output}");
        }
    }

    private static async Task<int> RunUnityCompileAsync(
        string targetDir,
        bool dryRun,
        string? unityExe,
        CancellationToken cancellationToken)
    {
        if (dryRun) return 0;
        var unitySh = Path.Combine(targetDir, "Tools", "unity.sh");
        var cmd = Cli.Wrap("bash")
            .WithArguments([unitySh, "compile"])
            .WithWorkingDirectory(targetDir)
            .WithValidation(CommandResultValidation.None);

        if (!string.IsNullOrEmpty(unityExe))
        {
            cmd = cmd.WithEnvironmentVariables(env => env.Set("UNITY_EXE", unityExe));
        }

        var result = await cmd.ExecuteBufferedAsync(Encoding.UTF8, Encoding.UTF8, cancellationToken);
        return result.ExitCode;
    }

    private static void AssertNoUpmResolutionErrors(string targetDir, bool dryRun)
    {
        if (dryRun) return;
        var logPath = Path.Combine(targetDir, "Logs", "batch-compile.log");
        if (!File.Exists(logPath)) return;

        var logText = File.ReadAllText(logPath);
        var errIdx = logText.IndexOf("An error occurred while resolving packages:", StringComparison.Ordinal);
        if (errIdx < 0) return;

        var snippetLen = Math.Min(600, logText.Length - errIdx);
        var lines = logText.Substring(errIdx, snippetLen)
            .Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries)
            .Take(8);
        throw new InvalidOperationException($"Unity Package Manager failed to resolve packages:\n{string.Join('\n', lines)}");
    }

    private static async Task<string> ToWslPathIfWindowsAsync(string path, CancellationToken cancellationToken)
    {
        if (path.Length >= 3 && char.IsAsciiLetter(path[0]) && path[1] == ':' && path[2] is '\\' or '/')
            return await WslInterop.ToWslPathAsync(path, cancellationToken);
        return path;
    }
}
