using System.CommandLine;
using Microsoft.Extensions.DependencyInjection;
using Sfm.Common.CommandLine;

namespace Sfm.Tools.Commands.Unity;

internal static class CommandRegistration
{
    public static void Register(Command parentCommand, IServiceCollection services)
    {
        services
            .AddTransient<CommandHandlers>()
            .AddSingleton<UnityRebindService>()
            .AddSingleton<UnityShaderExtractService>()
            .AddSingleton<UnityComputeExtractService>()
            .AddSingleton<UnityShaderCheckService>()
            .AddSingleton<UnityShaderMigrateService>()
            .AddSingleton<UnityComputeMigrateService>()
            .AddSingleton<UnityAddressablesDecodeService>()
            .AddSingleton<UnityBootstrapService>()
            .AddSingleton<UnityUpgradeService>()
            ;

        var command = parentCommand.AddCommand("unity",
            "Unity project bootstrap, upgrade, asset indexing, plugin acquisition, GUID rebinding, shader extraction/verification, Addressables decoding, and compiler log parsing");
        RegisterBootstrap(command, services);
        RegisterUpgrade(command, services);
        RegisterFetchPlugins(command, services);
        RegisterIndex(command, services);
        RegisterRebind(command, services);
        RegisterParseLog(command, services);
        RegisterExtractShaders(command, services);
        RegisterExtractComputes(command, services);
        RegisterCheckShader(command, services);
        RegisterCheckCompute(command, services);
        RegisterDecompileDxbc(command, services);
        RegisterMigrateShaders(command, services);
        RegisterMigrateComputes(command, services);
        RegisterScanShaders(command, services);
        RegisterScanComputes(command, services);
        RegisterDecodeAddressables(command, services);
    }

    private static void RegisterBootstrap(Command parentCommand, IServiceCollection services)
    {
        var command = parentCommand.AddCommand("bootstrap",
            "Bootstrap a standalone Unity Editor project (asset sync, polished script overlay, UPM package resolution, GUID rebinding, and compile verification)");

        var phaseOpt = command.AddOption(new Option<string?>("--phase")
        {
            Description = "Run a single phase (all, prepare, resolve-packages, rebind, verify-compile)",
        });
        var dryRunOpt = command.AddOption(new Option<bool?>("--dry-run")
        {
            Description = "Preview planned bootstrap operations without modifying files or launching Unity",
        });
        var targetDirOpt = AddBootstrapTargetDirOption(command);
        var configOpt = command.AddOption(new Option<string[]>("--config")
        {
            Description = "Additional YAML/JSON configuration file layered over config/unity-project-bootstrap.yaml (repeatable)",
            AllowMultipleArgumentsPerToken = false,
        });
        var cleanOpt = command.AddOption(new Option<bool>("--clean")
        {
            Description = "Remove extraneous files under Assets/, Packages/, and ProjectSettings/ while preserving .git/ and Library/",
        });
        var repoRootOpt = command.AddRepoRootOption();

        command.SetAction<CommandHandlers>(services,
            (handler, opts, ct) => handler.BootstrapAsync(
                opts.GetValue(repoRootOpt),
                opts.GetValue(configOpt) ?? [],
                opts.GetValue(phaseOpt),
                opts.GetValue(dryRunOpt),
                opts.GetValue(targetDirOpt),
                opts.GetValue(cleanOpt),
                ct));
    }

    private static void RegisterUpgrade(Command parentCommand, IServiceCollection services)
    {
        var command = parentCommand.AddCommand("upgrade",
            "Stage a GUID-mapped 3-way merge (--no-commit) between two upstream Git refs onto the working branch");

        var fromOpt = command.AddOption(new Option<string?>("--from")
        {
            Description = "Explicit base Git ref (tag, branch, or commit; defaults to merge-base of HEAD and --to)",
        });
        var toOpt = command.AddOption(new Option<string>("--to")
        {
            Description = "Target upstream Git ref (tag, branch, or commit) to merge onto HEAD",
            DefaultValueFactory = _ => "sfm/upstream",
        });
        var dryRunOpt = AddDryRunOption(command, "Preview GUID-mapped upgrade actions without modifying files or Git index");
        var targetDirOpt = AddBootstrapTargetDirOption(command);
        var repoRootOpt = command.AddRepoRootOption();

        command.SetAction<CommandHandlers>(services,
            (handler, opts, ct) => handler.UpgradeAsync(
                new UnityUpgradeOptions(
                    RepoRootOrStartPath: opts.GetValue(repoRootOpt)?.FullName,
                    TargetDirOverride: opts.GetValue(targetDirOpt)?.FullName,
                    FromRef: opts.GetValue(fromOpt),
                    ToRef: opts.GetRequiredValue(toOpt),
                    DryRun: opts.GetValue(dryRunOpt)),
                ct));
    }

    private static Option<DirectoryInfo?> AddBootstrapTargetDirOption(Command command) =>
        command.AddOption(new Option<DirectoryInfo?>("--target-dir")
        {
            Description = "Override target Unity project directory (defaults to unityProjectBootstrap.targetDir or unityProject.localDir)",
        });

    private static void RegisterFetchPlugins(Command parentCommand, IServiceCollection services)
    {
        var command = parentCommand.AddCommand("fetch-plugins",
            "Download and verify pinned external non-UPM Unity plugins (raw files, .zip/.nupkg archives, and pinned Git commits)");

        var installRootOpt = command.AddOption(new Option<DirectoryInfo?>("--install-root")
        {
            Description = "Destination directory for installed plugins (defaults to <repoRoot>/vendor/unity-plugins/install)",
        });
        var repoRootOpt = command.AddRepoRootOption();

        command.SetAction<CommandHandlers>(services,
            (handler, opts, ct) => handler.FetchPluginsAsync(
                opts.GetValue(repoRootOpt),
                opts.GetValue(installRootOpt),
                ct));
    }

    private static void RegisterIndex(Command parentCommand, IServiceCollection services)
    {
        var command = parentCommand.AddCommand("index",
            "Build unity-assets.sqlite from AssetRipper outputs (unity-project and primary-content)");

        var dataDirOpt = command.AddOption(new Option<DirectoryInfo?>("--data-dir")
        {
            Description = "Directory containing unity-project/ and primary-content/ (defaults to <repoRoot>/extracted/unity-assets/output)",
        });
        var outputOpt = command.AddOption(new Option<FileInfo?>("--output")
        {
            Description = "Destination SQLite database path (defaults to <data-dir>/unity-assets.sqlite)",
        });
        var il2CppDbOpt = command.AddOption(new Option<FileInfo?>("--il2cpp-db")
        {
            Description = "Optional il2cpp.sqlite for fast plugin type lookup (defaults to datasets.il2cppDatabase; falls back to PE metadata)",
        });
        var noIl2CppDbOpt = command.AddOption(new Option<bool>("--no-il2cpp-db")
        {
            Description = "Disable il2cpp.sqlite lookup and always read plugin types from PE metadata",
        });
        var repoRootOpt = command.AddRepoRootOption();

        command.SetAction<CommandHandlers>(services,
            (handler, opts) => handler.BuildAssetIndex(
                opts.GetValue(dataDirOpt),
                opts.GetValue(outputOpt),
                opts.GetValue(il2CppDbOpt),
                opts.GetValue(noIl2CppDbOpt),
                opts.GetValue(repoRootOpt)));
    }

    private static void RegisterRebind(Command parentCommand, IServiceCollection services)
    {
        var command = parentCommand.AddCommand("rebind",
            "Rebind YAML asset GUID references in-place (precompiled DLL MonoScripts to .cs, dummy shaders/computes to real assets)");

        var projectOpt = AddProjectOption(command);
        var dllMetaOpt = command.AddOption(new Option<string[]>("--dll-meta")
        {
            Description = "Path to a .dll.meta file whose DLL GUID should be rebound to .cs scripts (repeatable)",
            AllowMultipleArgumentsPerToken = false,
        });
        var dllMetaDirOpt = command.AddOption(new Option<string[]>("--dll-meta-dir")
        {
            Description = "Directory scanned recursively for *.dll.meta files to rebind (repeatable)",
            AllowMultipleArgumentsPerToken = false,
        });
        var excludeDllOpt = command.AddOption(new Option<string[]>("--exclude-dll")
        {
            Description = "DLL filename (with or without .dll) to exclude from --dll-meta-dir scanning (repeatable)",
            AllowMultipleArgumentsPerToken = false,
        });
        var sourceDirOpt = command.AddOption(new Option<string[]>("--source-dir")
        {
            Description = "Directory indexed for target .cs/.shader/.compute assets and .meta GUIDs (repeatable; defaults to <project>/Assets and <project>/Library/PackageCache)",
            AllowMultipleArgumentsPerToken = false,
        });
        var unityDataOpt = command.AddOption(new Option<DirectoryInfo?>("--unity-data") { Description = "Optional Unity Editor/Data directory to also index BuiltInPackages" });
        var remapShadersOpt = command.AddOption(new Option<bool>("--remap-shaders") { Description = "Enable dummy shader GUID remapping by Shader \"Name\"" });
        var dummyShaderDirOpt = command.AddOption(new Option<string[]>("--dummy-shader-dir") { Description = "Directory containing dummy .shader + .shader.meta files to remap (repeatable; implies --remap-shaders)", AllowMultipleArgumentsPerToken = false });
        var remapComputesOpt = command.AddOption(new Option<bool>("--remap-computes") { Description = "Enable dummy ComputeShader .asset GUID remapping to .compute by stem" });
        var dummyComputeDirOpt = command.AddOption(new Option<string[]>("--dummy-compute-dir") { Description = "Directory containing dummy ComputeShader .asset + .asset.meta files to remap (repeatable; implies --remap-computes)", AllowMultipleArgumentsPerToken = false });
        var remapSpritesOpt = command.AddOption(new Option<bool>("--remap-sprites") { Description = "Remap 1:1 tight-trimmed standalone Sprite .asset references back to native Texture2D Single sprites" });
        var dryRunOpt = AddDryRunOption(command, "Report planned GUID rewrites without modifying any files on disk");
        var failOnUnresolvedOpt = command.AddOption(new Option<bool>("--fail-on-unresolved") { Description = "Return exit code 1 if any targeted DLL script reference cannot be resolved" });

        command.SetAction<CommandHandlers>(services,
            (handler, opts) => handler.Rebind(
                new UnityRebindOptions(
                    ProjectDir: opts.GetRequiredValue(projectOpt).FullName,
                    DllMetaPaths: opts.GetValue(dllMetaOpt) ?? [],
                    DllMetaDirs: opts.GetValue(dllMetaDirOpt) ?? [],
                    ExcludeDlls: opts.GetValue(excludeDllOpt) ?? [],
                    SourceDirs: opts.GetValue(sourceDirOpt) ?? [],
                    UnityDataDir: opts.GetValue(unityDataOpt)?.FullName,
                    RemapShaders: opts.GetValue(remapShadersOpt),
                    DummyShaderDirs: opts.GetValue(dummyShaderDirOpt) ?? [],
                    RemapComputes: opts.GetValue(remapComputesOpt),
                    DummyComputeDirs: opts.GetValue(dummyComputeDirOpt) ?? [],
                    DryRun: opts.GetValue(dryRunOpt),
                    RemapSprites: opts.GetValue(remapSpritesOpt)),
                failOnUnresolved: opts.GetValue(failOnUnresolvedOpt)));
    }

    private static void RegisterParseLog(Command parentCommand, IServiceCollection services)
    {
        var command = parentCommand.AddCommand("parse-log",
            "Summarize C# compiler errors and warnings from a Unity Editor log file");

        var logOpt = command.AddOption(new Option<FileInfo>("--log")
        {
            Required = true,
            Description = "Path to Unity Editor batch-compile log file",
        });

        command.SetAction<CommandHandlers>(services,
            (handler, opts) => handler.ParseLog(opts.GetRequiredValue(logOpt)));
    }

    private static void RegisterExtractShaders(Command parentCommand, IServiceCollection services)
    {
        var command = parentCommand.AddCommand("extract-shaders",
            "Extract DXBC subprograms, VS/PS parameter layouts, co-occurring keyword pragmas, and 3Dmigoto annotated HLSL from AssetRipper shader dumps");

        var unityDbOpt = command.AddOption(new Option<FileInfo>("--unity-db")
        {
            Required = true,
            Description = "Path to unity-assets.sqlite",
        });
        var primaryRootOpt = command.AddOption(new Option<DirectoryInfo>("--primary-root")
        {
            Required = true,
            Description = "Root directory resolving shaders.json_path (e.g. extracted/unity-assets/output)",
        });
        var outDirOpt = command.AddOption(new Option<DirectoryInfo>("--out-dir")
        {
            Required = true,
            Description = "Output directory for per-shader folders (meta.json, *.dxbc, *.3dmigoto.hlsl, *.annotated.hlsl)",
        });
        var namePrefixOpt = command.AddOption(new Option<string[]>("--name-prefix")
        {
            Description = "Filter shaders by name prefix (repeatable; e.g. Custom/, Shader Graphs/; omit for all non-Hidden shaders)",
            AllowMultipleArgumentsPerToken = false,
        });
        var shaderOpt = command.AddOption(new Option<string[]>("--shader")
        {
            Description = "Filter shaders by exact Shader \"Name\" (repeatable; combined with --name-prefix and --guid via OR)",
            AllowMultipleArgumentsPerToken = false,
        });
        var guidOpt = command.AddOption(new Option<string[]>("--guid")
        {
            Description = "Filter shaders by exact .shader.meta GUID (repeatable; combined with --shader and --name-prefix via OR)",
            AllowMultipleArgumentsPerToken = false,
        });
        var decompilerOpt = command.AddOption(new Option<FileInfo?>("--decompiler")
        {
            Description = "Optional path to 3Dmigoto cmd_Decompiler.exe (defaults to vendor/3dmigoto/install/cmd_Decompiler.exe if present)",
        });
        var noDecompileOpt = command.AddOption(new Option<bool>("--no-decompile")
        {
            Description = "Skip 3Dmigoto DXBC decompilation and HLSL annotation even if cmd_Decompiler.exe is installed",
        });

        command.SetAction<CommandHandlers>(services,
            (handler, opts, ct) => handler.ExtractShadersAsync(new UnityShaderExtractOptions(
                UnityDbPath: opts.GetRequiredValue(unityDbOpt).FullName,
                PrimaryRoot: opts.GetRequiredValue(primaryRootOpt).FullName,
                OutDir: opts.GetRequiredValue(outDirOpt).FullName,
                NamePrefixes: opts.GetValue(namePrefixOpt) ?? [],
                DecompilerPath: opts.GetValue(decompilerOpt)?.FullName,
                ExactNames: opts.GetValue(shaderOpt) ?? [],
                Guids: opts.GetValue(guidOpt) ?? [],
                NoDecompile: opts.GetValue(noDecompileOpt)), ct));
    }

    private static void RegisterExtractComputes(Command parentCommand, IServiceCollection services)
    {
        var command = parentCommand.AddCommand("extract-computes",
            "Extract D3D11 cs_5_0 DXBC kernels, [numthreads], CB/SRV/UAV bindings, and 3Dmigoto annotated HLSL from AssetRipper ComputeShader .asset files");

        var unityDbOpt = command.AddOption(new Option<FileInfo>("--unity-db")
        {
            Required = true,
            Description = "Path to unity-assets.sqlite",
        });
        var exportedProjectOpt = command.AddOption(new Option<DirectoryInfo>("--exported-project")
        {
            Required = true,
            Description = "Path to AssetRipper ExportedProject root (containing Assets/)",
        });
        var outDirOpt = command.AddOption(new Option<DirectoryInfo>("--out-dir")
        {
            Required = true,
            Description = "Output directory for per-compute folders (meta.json, *.dxbc, *.3dmigoto.hlsl, *.annotated.hlsl)",
        });
        var nameOpt = command.AddOption(new Option<string[]>("--name")
        {
            Description = "Filter compute shaders by exact name (repeatable; combined with --name-prefix and --guid via OR)",
            AllowMultipleArgumentsPerToken = false,
        });
        var namePrefixOpt = command.AddOption(new Option<string[]>("--name-prefix")
        {
            Description = "Filter compute shaders by name prefix (repeatable)",
            AllowMultipleArgumentsPerToken = false,
        });
        var guidOpt = command.AddOption(new Option<string[]>("--guid")
        {
            Description = "Filter compute shaders by exact .asset.meta GUID (repeatable)",
            AllowMultipleArgumentsPerToken = false,
        });
        var decompilerOpt = command.AddOption(new Option<FileInfo?>("--decompiler")
        {
            Description = "Optional path to 3Dmigoto cmd_Decompiler.exe (defaults to vendor/3dmigoto/install/cmd_Decompiler.exe if present)",
        });
        var noDecompileOpt = command.AddOption(new Option<bool>("--no-decompile")
        {
            Description = "Skip 3Dmigoto DXBC decompilation and HLSL annotation even if cmd_Decompiler.exe is installed",
        });

        command.SetAction<CommandHandlers>(services,
            (handler, opts, ct) => handler.ExtractComputesAsync(new UnityComputeExtractOptions(
                UnityDbPath: opts.GetRequiredValue(unityDbOpt).FullName,
                ExportedProjectDir: opts.GetRequiredValue(exportedProjectOpt).FullName,
                OutDir: opts.GetRequiredValue(outDirOpt).FullName,
                ExactNames: opts.GetValue(nameOpt) ?? [],
                NamePrefixes: opts.GetValue(namePrefixOpt) ?? [],
                Guids: opts.GetValue(guidOpt) ?? [],
                DecompilerPath: opts.GetValue(decompilerOpt)?.FullName,
                NoDecompile: opts.GetValue(noDecompileOpt)), ct));
    }

    private static void RegisterCheckShader(Command parentCommand, IServiceCollection services)
    {
        var command = parentCommand.AddCommand("check-shader",
            "Compile a candidate .shader with UnityShaderCompiler.exe, verify DXBC VS->PS linkage & bindings, and run D3D11 WARP pixel/MRT/depth equivalence against original DXBC");

        var contractOpt = command.AddOption(new Option<FileInfo>("--contract")
        {
            Required = true,
            Description = "Path to shader verification contract JSON",
        });
        var shaderOpt = command.AddOption(new Option<FileInfo>("--shader")
        {
            Required = true,
            Description = "Path to candidate .shader file",
        });
        var unityDirOpt = command.AddOption(new Option<string?>("--unity-dir")
        {
            Description = "Unity Editor root directory (defaults to unityProject.unityExe in game.local.yaml)",
        });
        var projectDirOpt = command.AddOption(new Option<string?>("--project-dir")
        {
            Description = "Optional Unity project root for Packages/ include redirects and color space detection (auto-detected from --shader or game.local.yaml)",
        });
        var colorSpaceOpt = command.AddOption(new Option<string?>("--color-space")
        {
            Description = "Optional project color space override ('gamma' or 'linear'; auto-detected from ProjectSettings.asset if available)",
        });
        var lightmapEncodingOpt = command.AddOption(new Option<string?>("--lightmap-encoding")
        {
            Description = "Optional lightmap encoding override ('hdr', 'rgbm', or 'dldr'; auto-detected from ProjectSettings.asset / Unity version)",
        });
        var graphicsTierOpt = command.AddOption(new Option<int?>("--graphics-tier")
        {
            Description = "Optional Unity graphics hardware tier override (1, 2, or 3; maps to UNITY_HARDWARE_TIER1/2/3)",
        });
        var dumpDxbcDirOpt = command.AddOption(new Option<DirectoryInfo?>("--dump-dxbc-dir")
        {
            Description = "Optional directory to write compiled candidate DXBC blobs and binding JSONs for inspection",
        });
        var timeoutOpt = command.AddOption(new Option<int>("--timeout")
        {
            DefaultValueFactory = _ => 60,
            Description = "Timeout in seconds for Sfm.ShaderVerifier (default: 60)",
        });
        var repoRootOpt = command.AddRepoRootOption();

        command.SetAction<CommandHandlers>(services,
            (handler, opts, ct) => handler.CheckShaderAsync(new UnityShaderCheckOptions(
                ContractPath: opts.GetRequiredValue(contractOpt).FullName,
                ShaderPath: opts.GetRequiredValue(shaderOpt).FullName,
                UnityDir: opts.GetValue(unityDirOpt),
                RepoRoot: opts.GetValue(repoRootOpt)?.FullName,
                TimeoutSeconds: opts.GetValue(timeoutOpt),
                ProjectDir: opts.GetValue(projectDirOpt),
                ColorSpace: opts.GetValue(colorSpaceOpt),
                LightmapEncoding: opts.GetValue(lightmapEncodingOpt),
                DumpDxbcDir: opts.GetValue(dumpDxbcDirOpt)?.FullName,
                GraphicsTier: opts.GetValue(graphicsTierOpt)), ct));
    }

    private static void RegisterCheckCompute(Command parentCommand, IServiceCollection services)
    {
        var command = parentCommand.AddCommand("check-compute",
            "Compile a candidate .compute shader with UnityShaderCompiler.exe, verify [numthreads] and bindings, and run D3D11 WARP UAV readback equivalence against original DXBC");

        var contractOpt = command.AddOption(new Option<FileInfo>("--contract")
        {
            Required = true,
            Description = "Path to compute verification contract JSON",
        });
        var computeOpt = command.AddOption(new Option<FileInfo>("--compute")
        {
            Required = true,
            Description = "Path to candidate .compute file",
        });
        var unityDirOpt = command.AddOption(new Option<string?>("--unity-dir")
        {
            Description = "Unity Editor root directory (defaults to unityProject.unityExe in game.local.yaml)",
        });
        var projectDirOpt = command.AddOption(new Option<string?>("--project-dir")
        {
            Description = "Optional Unity project root for Packages/ include redirects",
        });
        var dumpDxbcDirOpt = command.AddOption(new Option<DirectoryInfo?>("--dump-dxbc-dir")
        {
            Description = "Optional directory to write compiled candidate DXBC blobs and binding JSONs for inspection",
        });
        var timeoutOpt = command.AddOption(new Option<int>("--timeout")
        {
            DefaultValueFactory = _ => 60,
            Description = "Timeout in seconds for Sfm.ShaderVerifier (default: 60)",
        });
        var repoRootOpt = command.AddRepoRootOption();

        command.SetAction<CommandHandlers>(services,
            (handler, opts, ct) => handler.CheckComputeAsync(new UnityComputeCheckOptions(
                ContractPath: opts.GetRequiredValue(contractOpt).FullName,
                ComputePath: opts.GetRequiredValue(computeOpt).FullName,
                UnityDir: opts.GetValue(unityDirOpt),
                RepoRoot: opts.GetValue(repoRootOpt)?.FullName,
                TimeoutSeconds: opts.GetValue(timeoutOpt),
                ProjectDir: opts.GetValue(projectDirOpt),
                DumpDxbcDir: opts.GetValue(dumpDxbcDirOpt)?.FullName), ct));
    }

    private static void RegisterDecompileDxbc(Command parentCommand, IServiceCollection services)
    {
        var command = parentCommand.AddCommand("decompile-dxbc",
            "Decompile a single DXBC blob with 3Dmigoto cmd_Decompiler.exe and optionally annotate registers from a bindings JSON");

        var dxbcOpt = command.AddOption(new Option<FileInfo>("--dxbc")
        {
            Required = true,
            Description = "Path to the .dxbc file to decompile",
        });
        var bindingsOpt = command.AddOption(new Option<FileInfo?>("--bindings")
        {
            Description = "Optional ShaderSubProgramParams bindings JSON for register symbol annotation",
        });
        var decompilerOpt = command.AddOption(new Option<FileInfo?>("--decompiler")
        {
            Description = "Optional path to 3Dmigoto cmd_Decompiler.exe (defaults to vendor/3dmigoto/install/cmd_Decompiler.exe)",
        });

        command.SetAction<CommandHandlers>(services,
            (handler, opts, ct) => handler.DecompileDxbcAsync(new UnityDecompileDxbcOptions(
                DxbcPath: opts.GetRequiredValue(dxbcOpt).FullName,
                BindingsPath: opts.GetValue(bindingsOpt)?.FullName,
                DecompilerPath: opts.GetValue(decompilerOpt)?.FullName), ct));
    }

    private static void RegisterMigrateShaders(Command parentCommand, IServiceCollection services)
    {
        var command = parentCommand.AddCommand("migrate-shaders",
            "Verify committed shader overrides against current unity-assets.sqlite (keep unchanged, update bindings, stash changed/removed to stale/)");

        var overridesDirOpt = command.AddOption(new Option<DirectoryInfo?>("--overrides-dir")
        {
            Description = "Directory containing <slug>.shader + <slug>.json overrides (defaults to datasets.reconstructedShadersRoot or extracted/reconstructed-shaders/overrides)",
        });
        var unityDbOpt = command.AddOption(new Option<FileInfo?>("--unity-db")
        {
            Description = "Path to unity-assets.sqlite (defaults to datasets.unityDatabase)",
        });
        var primaryRootOpt = command.AddOption(new Option<DirectoryInfo?>("--primary-root")
        {
            Description = "Root directory resolving shaders.json_path (defaults to directory containing --unity-db)",
        });
        var dryRunOpt = AddDryRunOption(command, "Preview shader migration actions without moving or modifying files");
        var repoRootOpt = command.AddRepoRootOption();

        command.SetAction<CommandHandlers>(services,
            (handler, opts) => handler.MigrateShaders(new UnityShaderMigrateOptions(
                OverridesDir: opts.GetValue(overridesDirOpt)?.FullName,
                UnityDbPath: opts.GetValue(unityDbOpt)?.FullName,
                PrimaryRoot: opts.GetValue(primaryRootOpt)?.FullName,
                DryRun: opts.GetValue(dryRunOpt),
                RepoRootOrStartPath: opts.GetValue(repoRootOpt)?.FullName)));
    }

    private static void RegisterMigrateComputes(Command parentCommand, IServiceCollection services)
    {
        var command = parentCommand.AddCommand("migrate-computes",
            "Verify committed compute shader overrides against current unity-assets.sqlite (keep unchanged, update bindings, stash changed/removed to stale-computes/)");

        var overridesDirOpt = command.AddOption(new Option<DirectoryInfo?>("--overrides-dir")
        {
            Description = "Directory containing <slug>.compute + <slug>.json overrides (defaults to extracted/reconstructed-shaders/computes)",
        });
        var unityDbOpt = command.AddOption(new Option<FileInfo?>("--unity-db")
        {
            Description = "Path to unity-assets.sqlite (defaults to datasets.unityDatabase)",
        });
        var exportedProjectOpt = command.AddOption(new Option<DirectoryInfo?>("--exported-project")
        {
            Description = "Path to ExportedProject root (defaults to datasets.exportedProjectDir or <dbDir>/unity-project/ExportedProject)",
        });
        var dryRunOpt = AddDryRunOption(command, "Preview compute migration actions without moving or modifying files");
        var repoRootOpt = command.AddRepoRootOption();

        command.SetAction<CommandHandlers>(services,
            (handler, opts) => handler.MigrateComputes(new UnityComputeMigrateOptions(
                OverridesDir: opts.GetValue(overridesDirOpt)?.FullName,
                UnityDbPath: opts.GetValue(unityDbOpt)?.FullName,
                ExportedProjectDir: opts.GetValue(exportedProjectOpt)?.FullName,
                DryRun: opts.GetValue(dryRunOpt),
                RepoRootOrStartPath: opts.GetValue(repoRootOpt)?.FullName)));
    }

    private static void RegisterScanShaders(Command parentCommand, IServiceCollection services)
    {
        var command = parentCommand.AddCommand("scan-shaders",
            "Scan Assets/**/*.shader in a Unity project for shader names, .meta GUIDs, DummyShader stubs, and the sibling stale/ directory");

        var projectOpt = AddProjectOption(command);
        var overridesDirOpt = command.AddOption(new Option<DirectoryInfo?>("--overrides-dir")
        {
            Description = "Optional overrides directory used to resolve sibling stale/ directory (defaults to datasets.reconstructedShadersRoot)",
        });
        var repoRootOpt = command.AddRepoRootOption();

        command.SetAction<CommandHandlers>(services,
            (handler, opts) => handler.ScanShaders(
                opts.GetRequiredValue(projectOpt),
                opts.GetValue(overridesDirOpt),
                opts.GetValue(repoRootOpt)));
    }

    private static void RegisterScanComputes(Command parentCommand, IServiceCollection services)
    {
        var command = parentCommand.AddCommand("scan-computes",
            "Scan Assets/**/*.asset for !u!72 ComputeShader dummies and Assets/**/*.compute files in a Unity project");

        var projectOpt = AddProjectOption(command);
        var overridesDirOpt = command.AddOption(new Option<DirectoryInfo?>("--overrides-dir")
        {
            Description = "Optional computes overrides directory used to resolve sibling stale-computes/ directory",
        });
        var repoRootOpt = command.AddRepoRootOption();

        command.SetAction<CommandHandlers>(services,
            (handler, opts) => handler.ScanComputes(
                opts.GetRequiredValue(projectOpt),
                opts.GetValue(overridesDirOpt),
                opts.GetValue(repoRootOpt)));
    }

    private static void RegisterDecodeAddressables(Command parentCommand, IServiceCollection services)
    {
        var command = parentCommand.AddCommand("decode-addressables",
            "Decode an Addressables catalog.json into a setup manifest matched against live Assets/ .meta GUIDs and paths");

        var catalogOpt = command.AddOption(new Option<FileInfo>("--catalog")
        {
            Required = true,
            Description = "Path to original StreamingAssets/aa/catalog.json",
        });
        var projectOpt = AddProjectOption(command);
        var outManifestOpt = command.AddOption(new Option<FileInfo>("--out-manifest")
        {
            Required = true,
            Description = "Output JSON manifest path for Addressables setup",
        });
        var dryRunOpt = AddDryRunOption(command, "Report decoded entries without writing the manifest file");

        command.SetAction<CommandHandlers>(services,
            (handler, opts) => handler.DecodeAddressables(new UnityAddressablesDecodeOptions(
                CatalogPath: opts.GetRequiredValue(catalogOpt).FullName,
                ProjectDir: opts.GetRequiredValue(projectOpt).FullName,
                OutManifestPath: opts.GetRequiredValue(outManifestOpt).FullName,
                DryRun: opts.GetValue(dryRunOpt))));
    }

    private static Option<DirectoryInfo> AddProjectOption(Command command) =>
        command.AddOption(new Option<DirectoryInfo>("--project")
        {
            Required = true,
            Description = "Target Unity project root directory (containing Assets/)",
        });

    private static Option<bool> AddDryRunOption(Command command, string description) =>
        command.AddOption(new Option<bool>("--dry-run")
        {
            Description = description,
        });
}
