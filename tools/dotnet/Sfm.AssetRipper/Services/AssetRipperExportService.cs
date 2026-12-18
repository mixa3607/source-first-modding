using System.Diagnostics;
using AssetRipper.Export.Configuration;
using AssetRipper.Export.PrimaryContent;
using AssetRipper.Import.Logging;
using AssetRipper.IO.Files;
using JetBrains.Annotations;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Sfm.AssetRipper.Pipeline;
using Sfm.AssetRipper.Pipeline.Modifiers.Guids;
using Sfm.Common.Services;
using RipperLogger = AssetRipper.Import.Logging.Logger;

namespace Sfm.AssetRipper.Services;

internal sealed record AssetRipperExportOptions(
    string[] Inputs,
    string? UnityProjectDir,
    string? PrimaryContentDir,
    string? GuidBaselineDir,
    string[] PackageSourceDirs,
    string? LogFilePath,
    bool Overwrite);

[UsedImplicitly(ImplicitUseTargetFlags.WithMembers)]
internal sealed record AssetRipperExportResult(
    IReadOnlyList<string> Inputs,
    string UnityVersion,
    string ScriptingBackend,
    string? PrimaryContentDir,
    string? UnityProjectDir,
    string? LogFile,
    IReadOnlyList<string> Modifiers,
    long DurationMs);

internal sealed class AssetRipperExportService
{
    private readonly IServiceProvider _services;
    private readonly ILogger<AssetRipperExportService> _logger;

    public AssetRipperExportService(
        IServiceProvider services,
        ILogger<AssetRipperExportService> logger)
    {
        _services = services;
        _logger = logger;
    }

    public AssetRipperExportResult Export(AssetRipperExportOptions options)
    {
        if (string.IsNullOrWhiteSpace(options.UnityProjectDir) &&
            string.IsNullOrWhiteSpace(options.PrimaryContentDir))
        {
            throw new ArgumentException("At least one of --unity-project or --primary-content must be specified.");
        }

        var resolvedInputs = new string[options.Inputs.Length];
        for (var i = 0; i < options.Inputs.Length; i++)
        {
            var full = Path.GetFullPath(options.Inputs[i]);
            if (!File.Exists(full) && !Directory.Exists(full))
                throw new FileNotFoundException($"Input path does not exist: '{full}'.", full);

            resolvedInputs[i] = full;
        }

        var resolvedPrimary = !string.IsNullOrWhiteSpace(options.PrimaryContentDir)
            ? Path.GetFullPath(options.PrimaryContentDir)
            : null;
        var resolvedUnity = !string.IsNullOrWhiteSpace(options.UnityProjectDir)
            ? Path.GetFullPath(options.UnityProjectDir)
            : null;
        var resolvedGuidBaseline = !string.IsNullOrWhiteSpace(options.GuidBaselineDir)
            ? Path.GetFullPath(options.GuidBaselineDir)
            : null;
        if (resolvedGuidBaseline is not null && !Directory.Exists(resolvedGuidBaseline))
            throw new DirectoryNotFoundException($"GUID baseline directory does not exist: '{resolvedGuidBaseline}'.");

        var resolvedPackageSources = new string[options.PackageSourceDirs.Length];
        for (var i = 0; i < options.PackageSourceDirs.Length; i++)
        {
            var full = Path.GetFullPath(options.PackageSourceDirs[i]);
            if (!Directory.Exists(full))
                throw new DirectoryNotFoundException($"Package source directory does not exist: '{full}'.");

            resolvedPackageSources[i] = full;
        }

        var resolvedLogFile = !string.IsNullOrWhiteSpace(options.LogFilePath) ? Path.GetFullPath(options.LogFilePath) : null;

        ValidateOutputOverlaps(resolvedPrimary, resolvedUnity, resolvedInputs, resolvedPackageSources, resolvedLogFile);

        var sw = Stopwatch.StartNew();
        var originalOut = Console.Out;
        Console.SetOut(Console.Error);
        var enabledModifiers = new List<IRipperPipelineModifier>();
        try
        {
            ConfigureRipperLogging(resolvedLogFile);

            var settings = new FullConfiguration();
            settings.LogConfigurationValues();

            var resolvedOptions = options with
            {
                Inputs = resolvedInputs,
                PrimaryContentDir = resolvedPrimary,
                UnityProjectDir = resolvedUnity,
                GuidBaselineDir = resolvedGuidBaseline,
                PackageSourceDirs = resolvedPackageSources,
                LogFilePath = resolvedLogFile,
            };
            var context = new RipperPipelineContext(settings, resolvedOptions)
            {
                Addressables = resolvedUnity is not null
                    ? AddressablesGuidMap.LoadFromInputs(resolvedInputs, _logger)
                    : null,
            };
            enabledModifiers.AddRange(_services.GetServices<IRipperPipelineModifier>().Where(m => m.IsEnabled(context)));
            if (enabledModifiers.Count > 0)
            {
                _logger.LogInformation(
                    "Active pipeline modifiers: {Modifiers}",
                    string.Join(", ", enabledModifiers.Select(m => m.Name)));
            }

            // Initialize modifiers (e.g. load --guid-baseline) before wiping --unity-project on --overwrite.
            foreach (var modifier in enabledModifiers)
                modifier.OnExportStarting(context);

            PrepareOutputDirectory(resolvedPrimary, options.Overwrite);
            PrepareOutputDirectory(resolvedUnity, options.Overwrite);

            var exportHandler = new SfmExportHandler(context, enabledModifiers);
            _logger.LogInformation("Loading and processing {Count} input path(s)...", resolvedInputs.Length);
            var gameData = exportHandler.LoadAndProcess(resolvedInputs, LocalFileSystem.Instance);

            if (resolvedPrimary is not null)
            {
                _logger.LogInformation("Exporting primary content to {Path}...", resolvedPrimary);
                Directory.CreateDirectory(resolvedPrimary);
                settings.ExportRootPath = resolvedPrimary;
                var primaryFileSystem = new CaseInsensitiveExportFileSystem(resolvedPrimary, _logger);
                var primaryExporter = PrimaryContentExporter.CreateDefault(gameData, settings);
                primaryExporter.Export(gameData.GameBundle, settings, primaryFileSystem);
                LogResolvedCaseCollisions(primaryFileSystem, resolvedPrimary);
            }

            if (resolvedUnity is not null)
            {
                _logger.LogInformation("Exporting Unity project to {Path}...", resolvedUnity);
                Directory.CreateDirectory(resolvedUnity);
                var unityFileSystem = new CaseInsensitiveExportFileSystem(resolvedUnity, _logger);
                exportHandler.Export(gameData, resolvedUnity, unityFileSystem);
                LogResolvedCaseCollisions(unityFileSystem, resolvedUnity);
            }

            sw.Stop();
            _logger.LogInformation("Export finished in {DurationMs} ms.", sw.ElapsedMilliseconds);

            return new AssetRipperExportResult(
                Inputs: resolvedInputs,
                UnityVersion: gameData.ProjectVersion.ToString(),
                ScriptingBackend: gameData.AssemblyManager.ScriptingBackend.ToString(),
                PrimaryContentDir: resolvedPrimary,
                UnityProjectDir: resolvedUnity,
                LogFile: resolvedLogFile,
                Modifiers: enabledModifiers.Select(m => m.Name).ToList(),
                DurationMs: sw.ElapsedMilliseconds);
        }
        finally
        {
            foreach (var modifier in enabledModifiers)
            {
                try
                {
                    modifier.OnExportFinished();
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "Cleanup failed for pipeline modifier {Modifier}", modifier.Name);
                }
            }

            Console.SetOut(originalOut);
            RipperLogger.Clear();
        }
    }

    private static void ValidateOutputOverlaps(
        string? primaryDir,
        string? unityDir,
        IReadOnlyList<string> inputs,
        IReadOnlyList<string> packageSources,
        string? logFile)
    {
        if (primaryDir is not null && unityDir is not null && PathSafety.PathsOverlap(primaryDir, unityDir))
            throw new ArgumentException($"--primary-content '{primaryDir}' and --unity-project '{unityDir}' cannot overlap.");

        foreach (var outputDir in new[] { primaryDir, unityDir })
        {
            if (outputDir is null)
                continue;

            foreach (var input in inputs)
            {
                if (PathSafety.PathsOverlap(outputDir, input))
                    throw new ArgumentException($"Output directory '{outputDir}' cannot overlap with --input '{input}'.");
            }

            foreach (var pkgSource in packageSources)
            {
                if (PathSafety.PathsOverlap(outputDir, pkgSource))
                    throw new ArgumentException($"Output directory '{outputDir}' cannot overlap with --package-source '{pkgSource}'.");
            }

            if (logFile is not null && PathSafety.PathsOverlap(outputDir, logFile))
                throw new ArgumentException($"Output directory '{outputDir}' cannot overlap with --log-file '{logFile}'.");
        }
    }

    private void LogResolvedCaseCollisions(CaseInsensitiveExportFileSystem fileSystem, string rootDir)
    {
        if (fileSystem.CaseCollisionsResolved > 0)
        {
            _logger.LogInformation(
                "Resolved {Count} case-insensitive path collision(s) under {Root}",
                fileSystem.CaseCollisionsResolved,
                rootDir);
        }
    }

    private void PrepareOutputDirectory(string? path, bool overwrite)
    {
        if (path is null || !Directory.Exists(path) || !Directory.EnumerateFileSystemEntries(path).Any())
            return;

        if (!overwrite)
            throw new IOException($"Output directory is not empty (pass --overwrite to replace): '{path}'.");

        _logger.LogInformation("Removing existing output directory {Path}", path);
        Directory.Delete(path, recursive: true);
    }

    private void ConfigureRipperLogging(string? logFilePath)
    {
        RipperLogger.Clear();
        RipperLogger.Add(new RipperLogBridge(_logger));
        if (logFilePath is not null)
        {
            var logDir = Path.GetDirectoryName(logFilePath);
            if (!string.IsNullOrEmpty(logDir))
                Directory.CreateDirectory(logDir);

            RipperLogger.Add(new FileLogger(logFilePath));
        }

        RipperLogger.LogSystemInformation("Sfm.AssetRipper");
    }
}
