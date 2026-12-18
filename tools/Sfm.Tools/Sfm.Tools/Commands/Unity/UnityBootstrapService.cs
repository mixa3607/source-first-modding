using System.Diagnostics;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.RegularExpressions;
using CliWrap;
using CliWrap.Buffered;
using Microsoft.Extensions.Logging;
using Sfm.Common.Services;
using Sfm.Tools.Services;
using Sfm.Tools.Services.Unity;
using Sfm.Tools.Services.Unity.Bootstrap;

namespace Sfm.Tools.Commands.Unity;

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
            prepare = await RunPreparePhaseAsync(config, cancellationToken);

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

        var resolved = OperatingSystem.IsLinux() && UnityBootstrapConfigLoader.IsWindowsDrivePath(raw)
            ? await WslInterop.ToWslPathAsync(raw, cancellationToken)
            : raw;
        if (!File.Exists(resolved))
            throw new FileNotFoundException($"Unity executable not found: '{resolved}'.", resolved);

        return resolved;
    }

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
                throw new FileNotFoundException($"External plugin source missing: '{ext.Source}'. Run ./vendor/unity-plugins/fetch.sh first.", ext.Source);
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
            _logger.LogInformation("Disambiguated {Count} case-colliding Asset(s) with preserved .meta GUIDs", caseCollisionsResolved);
            foreach (var remap in assetsCasePlan.Remaps.Where(r => r.InResources))
                _logger.LogWarning("Case collision inside Resources/: {Src} -> {Dest} (verify Resources.Load path)", remap.SrcRel, remap.DestRel);
        }

        await SyncDirectoryAsync(config.TemplateDir, config.TargetDir, config.DryRun, [], cancellationToken);
        EnsureUnityScriptExecutable(config.TargetDir, config.DryRun);

        var urpCreated = config.UrpMaterialVersion is { } urpVer &&
                         _fixes.EnsureUrpProjectSettings(config.TargetDir, urpVer, config.DryRun);

        var assetScan = _fixes.ScanAndFixAssetTree(config.TargetDir, config.DryRun, config.ExportedProjectDir);
        var rgbmResult = _fixes.PatchProjectSettingsForRgbmLightmaps(
            config.TargetDir, config.DryRun, assetScan.RgbmDetected, config.ExportedProjectDir);

        _logger.LogInformation("Updated quality: 0 -> 0.75 in {Count} .ogg.meta file(s)", assetScan.OggMetasQualityFixed);

        var (primaryCopied, primarySkipped) = primarySrc is not null
            ? OverlayScripts(primarySrc, Path.Combine(config.TargetDir, config.PrimaryAssemblyDest.Replace('/', Path.DirectorySeparatorChar)), config.TargetDir, excludeMatchers, config.DryRun, generateMetas: false)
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
            var destPath = Path.Combine(config.TargetDir, ext.Dest.Replace('/', Path.DirectorySeparatorChar));
            var metaPath = $"{destPath}.meta";
            var fallbackMeta = Path.Combine(config.ExportedProjectDir, $"{ext.Dest}.meta".Replace('/', Path.DirectorySeparatorChar));
            if (ext.PreserveMeta && !File.Exists(metaPath) && !(config.DryRun && File.Exists(fallbackMeta)))
                throw new FileNotFoundException($"Expected existing meta file to preserve GUID: '{metaPath}'.", metaPath);

            if (!config.DryRun)
                FileOps.CopyFileIfChanged(ext.Source, destPath);

            externalPluginsReplaced.Add(ext.Dest);
        }

        IReadOnlyDictionary<string, string>? ensureIfMissing = assetScan.SpritesDetected
            ? new Dictionary<string, string>(StringComparer.Ordinal) { [UnityProjectFixesService.SpritePackageName] = UnityProjectFixesService.SpritePackageVersion }
            : null;
        var manifestResult = _fixes.PatchManifestJson(
            config.TargetDir, config.ExportedProjectDir, config.Packages, config.DryRun, ensureIfMissing);

        var pluginsRemoved = config.RemovePlugins
            .Where(relDll => _fixes.RemovePluginAndMeta(config.TargetDir, relDll, config.DryRun))
            .ToList();

        return new BootstrapPrepareResult(
            PrimaryScriptsCopied: primaryCopied,
            PrimaryScriptsSkipped: primarySkipped,
            LocalAssembliesInstalled: localAssembliesInstalled,
            ExternalPluginsReplaced: externalPluginsReplaced,
            PackagesMerged: manifestResult.Configured,
            PluginsRemoved: pluginsRemoved,
            UrpProjectSettingsCreated: urpCreated,
            RgbmLightmapSettingsPatched: rgbmResult.Patched,
            OggMetasQualityFixed: assetScan.OggMetasQualityFixed,
            CaseCollisionsResolved: caseCollisionsResolved,
            CaseCollisions: assetsCasePlan.Remaps,
            SpritePackageAdded: manifestResult.AddedMissing.Contains(UnityProjectFixesService.SpritePackageName),
            LocalRebinds: localRebinds);
    }

    private (int Copied, int Skipped) OverlayScripts(
        string srcDir,
        string destRoot,
        string projectRoot,
        IReadOnlyList<Regex> excludeMatchers,
        bool dryRun,
        bool generateMetas)
    {
        var casePlan = _caseCollisionPlanner.PlanRemaps(srcDir, excludeMatchers);
        var remapMap = casePlan.Remaps.ToDictionary(r => r.SrcRel, r => r.DestRel, StringComparer.Ordinal);
        var copied = 0;
        var skipped = 0;

        foreach (var srcFile in Directory.EnumerateFiles(srcDir, "*", SearchOption.AllDirectories))
        {
            var rel = PathSafety.GetRelativeUnixPath(srcDir, srcFile);
            if (UnityBootstrapGlob.IsExcluded(rel, excludeMatchers))
            {
                skipped++;
                continue;
            }

            var destRel = remapMap.GetValueOrDefault(rel, rel);
            if (rel.EndsWith(".meta", StringComparison.OrdinalIgnoreCase) &&
                remapMap.TryGetValue(rel[..^5], out var mappedAsset))
            {
                destRel = $"{mappedAsset}.meta";
            }

            var destFile = Path.Combine(destRoot, destRel.Replace('/', Path.DirectorySeparatorChar));
            if (!dryRun)
            {
                var destParent = Path.GetDirectoryName(destFile);
                if (!string.IsNullOrEmpty(destParent))
                {
                    Directory.CreateDirectory(destParent);
                    if (generateMetas)
                        _fixes.EnsureFolderMetaTree(projectRoot, destParent);
                }

                FileOps.CopyFileIfChanged(srcFile, destFile);
                if (generateMetas && rel.EndsWith(".cs", StringComparison.Ordinal))
                    _fixes.WriteCsMetaIfMissing(projectRoot, destFile);
            }

            copied++;
        }

        return (copied, skipped);
    }

    private LocalAssemblyRebindReport? InstallLocalAssembly(
        ResolvedUnityBootstrapConfig config,
        LocalAssemblySpec spec,
        IReadOnlyList<Regex> excludeMatchers)
    {
        var srcDir = spec.SourceDir is not null
            ? Path.GetFullPath(spec.SourceDir, config.RepoRoot)
            : Path.Combine(config.LoweredRoot, spec.Name);
        if (!Directory.Exists(srcDir))
            throw new DirectoryNotFoundException($"Local assembly source directory not found for '{spec.Name}': '{srcDir}'.");

        var destRoot = Path.Combine(config.TargetDir, spec.DestDir.Replace('/', Path.DirectorySeparatorChar));
        _logger.LogInformation("Installing local assembly '{Name}' -> {DestDir}", spec.Name, spec.DestDir);

        if (!config.DryRun)
        {
            Directory.CreateDirectory(destRoot);
            _fixes.EnsureFolderMetaTree(config.TargetDir, destRoot);
        }

        OverlayScripts(srcDir, destRoot, config.TargetDir, excludeMatchers, config.DryRun, generateMetas: true);

        var asmdefPath = Path.Combine(destRoot, $"{spec.Name}.asmdef");
        if (!File.Exists(Path.Combine(srcDir, $"{spec.Name}.asmdef")) && !config.DryRun)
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

        if (spec.StubDll is null) return null;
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
        var unityExitCode = await RunUnityCompileAsync(config.TargetDir, config.DryRun, unityExe, cancellationToken);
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

    private BootstrapRebindPhaseResult RunRebindPhase(ResolvedUnityBootstrapConfig config, string? unityDataDir)
    {
        _logger.LogInformation("=== Phase 3: rebind (package resources + UPM plugins + shaders) ===");
        var unpackedResources = _packageUnpacker.UnpackConfiguredResources(config);

        if (config.DryRun && !Directory.Exists(Path.Combine(config.TargetDir, "Assets")))
        {
            _logger.LogInformation("Skipping rebind scan in dry-run (target Assets/ not yet synced).");
            return new BootstrapRebindPhaseResult(unpackedResources, null, null, [], null);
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

        var dummyShaderDirs = config.RemapShaders ? ResolveExistingDirs(config.TargetDir, config.DummyShaderDirs) : [];
        var dummyComputeDirs = config.RemapComputes ? ResolveExistingDirs(config.TargetDir, config.DummyComputeDirs) : [];
        var hasAssetRemaps = dummyShaderDirs.Count > 0 || config.DedupDummyShaders || dummyComputeDirs.Count > 0;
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
                dedupDummyShaders: config.DedupDummyShaders));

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

        var serializeRefFix = config.FixSerializeRefV1
            ? _serializeRefFixService.Fix(new UnitySerializeRefFixOptions(config.TargetDir, config.DryRun))
            : null;

        return new BootstrapRebindPhaseResult(unpackedResources, primaryReport, relaxedReport, pluginsRemoved, serializeRefFix);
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
        bool dedupDummyShaders = false) =>
        new(
            ProjectDir: projectDir,
            DllMetaPaths: dllMetaPaths ?? [],
            DllMetaDirs: [],
            ExcludeDlls: [],
            SourceDirs: sourceDirs ?? [],
            UnityDataDir: unityDataDir,
            RemapShaders: dummyShaderDirs is { Count: > 0 },
            DummyShaderDirs: dummyShaderDirs ?? [],
            RemapComputes: dummyComputeDirs is { Count: > 0 },
            DummyComputeDirs: dummyComputeDirs ?? [],
            DedupDummyShaders: dedupDummyShaders,
            DryRun: dryRun);

    private static void EnsureUnityScriptExecutable(string targetDir, bool dryRun)
    {
        var unitySh = Path.Combine(targetDir, "Tools", "unity.sh");
        if (dryRun || !OperatingSystem.IsLinux() || !File.Exists(unitySh))
            return;

        try
        {
            File.SetUnixFileMode(
                unitySh,
                UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute |
                UnixFileMode.GroupRead | UnixFileMode.GroupExecute |
                UnixFileMode.OtherRead | UnixFileMode.OtherExecute);
        }
        catch (IOException)
        {
            // NTFS/drvfs mounts may ignore POSIX mode bits.
        }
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
        args.Add($"{src.TrimEnd('/', '\\')}/");
        args.Add($"{dest.TrimEnd('/', '\\')}/");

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

    private async Task<int> RunUnityCompileAsync(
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
            cmd = cmd.WithEnvironmentVariables(env => env.Set("UNITY_EXE", unityExe));

        var result = await cmd.ExecuteBufferedAsync(Encoding.UTF8, Encoding.UTF8, cancellationToken);
        if (result.ExitCode != 0)
        {
            var detail = !string.IsNullOrWhiteSpace(result.StandardError)
                ? result.StandardError.Trim()
                : result.StandardOutput.Trim();
            if (!string.IsNullOrEmpty(detail))
                _logger.LogWarning("Tools/unity.sh compile exited {ExitCode}: {Output}", result.ExitCode, detail);
        }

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
}
