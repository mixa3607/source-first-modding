using System.CommandLine;
using AssetRipper.Export.Configuration;
using AssetRipper.Export.PrimaryContent;
using AssetRipper.Import.Logging;
using AssetRipper.IO.Files;
using Microsoft.Extensions.Logging;
using ILogger = Microsoft.Extensions.Logging.ILogger;
using RipperLogger = AssetRipper.Import.Logging.Logger;

namespace Sfm.AssetRipper;

public static class Program
{
    public static async Task<int> Main(string[] args)
    {
        var rootCommand = new RootCommand("Headless AssetRipper CLI for Source-First Modding");
        var logLevelOption = new Option<LogLevel>("--log-level", "-l")
        {
            Description = "Diagnostic log level",
            DefaultValueFactory = _ => LogLevel.Information,
        };
        rootCommand.Add(logLevelOption);

        var exportCommand = new Command("export", "Load Unity game files once and export requested views");
        var inputOption = new Option<string[]>("--input", "-i")
        {
            Description = "Input game directory or file path (repeatable)",
            Required = true,
            AllowMultipleArgumentsPerToken = true,
        };
        var unityProjectOption = new Option<string?>("--unity-project")
        {
            Description = "Output directory for the reconstructed Unity project",
        };
        var primaryContentOption = new Option<string?>("--primary-content")
        {
            Description = "Output directory for primary content assets",
        };
        var logFileOption = new Option<string?>("--log-file")
        {
            Description = "Write AssetRipper diagnostic log to this file",
        };
        var overwriteOption = new Option<bool>("--overwrite")
        {
            Description = "Delete existing non-empty output directories before exporting",
        };

        exportCommand.Add(inputOption);
        exportCommand.Add(unityProjectOption);
        exportCommand.Add(primaryContentOption);
        exportCommand.Add(logFileOption);
        exportCommand.Add(overwriteOption);

        exportCommand.SetAction(parseResult =>
        {
            var logLevel = parseResult.GetValue(logLevelOption);
            using var loggerFactory = LoggerFactory.Create(builder =>
            {
                builder.SetMinimumLevel(logLevel);
                builder.AddSimpleConsole(options =>
                {
                    options.SingleLine = true;
                    options.TimestampFormat = "HH:mm:ss ";
                });
            });
            var logger = loggerFactory.CreateLogger("Sfm.AssetRipper");

            return RunExport(
                logger,
                parseResult.GetValue(inputOption)!,
                parseResult.GetValue(unityProjectOption),
                parseResult.GetValue(primaryContentOption),
                parseResult.GetValue(logFileOption),
                parseResult.GetValue(overwriteOption));
        });

        rootCommand.Add(exportCommand);

        var parseResult = rootCommand.Parse(args);
        return await parseResult.InvokeAsync(new InvocationConfiguration
        {
            Error = Console.Error,
            Output = Console.Out,
        });
    }

    private static int RunExport(
        ILogger logger,
        string[] inputPaths,
        string? unityProjectDir,
        string? primaryContentDir,
        string? logFilePath,
        bool overwrite)
    {
        if (string.IsNullOrWhiteSpace(unityProjectDir) && string.IsNullOrWhiteSpace(primaryContentDir))
        {
            logger.LogError("At least one of --unity-project or --primary-content must be specified.");
            return 2;
        }

        var resolvedInputs = new string[inputPaths.Length];
        for (var i = 0; i < inputPaths.Length; i++)
        {
            var full = Path.GetFullPath(inputPaths[i]);
            if (!File.Exists(full) && !Directory.Exists(full))
            {
                logger.LogError("Input path does not exist: {Path}", full);
                return 2;
            }

            resolvedInputs[i] = full;
        }

        var resolvedPrimary = primaryContentDir is not null ? Path.GetFullPath(primaryContentDir) : null;
        var resolvedUnity = unityProjectDir is not null ? Path.GetFullPath(unityProjectDir) : null;

        if (!PrepareOutputDirectory(logger, resolvedPrimary, overwrite) ||
            !PrepareOutputDirectory(logger, resolvedUnity, overwrite))
        {
            return 2;
        }

        ConfigureRipperLogging(logFilePath);

        var settings = new FullConfiguration();
        settings.LogConfigurationValues();

        var exportHandler = new SfmExportHandler(settings);
        logger.LogInformation("Loading and processing {Count} input path(s)...", resolvedInputs.Length);
        var gameData = exportHandler.LoadAndProcess(resolvedInputs, LocalFileSystem.Instance);

        if (resolvedPrimary is not null)
        {
            logger.LogInformation("Exporting primary content to {Path}...", resolvedPrimary);
            Directory.CreateDirectory(resolvedPrimary);
            settings.ExportRootPath = resolvedPrimary;
            PrimaryContentExporter.CreateDefault(gameData, settings)
                .Export(gameData.GameBundle, settings, LocalFileSystem.Instance);
        }

        if (resolvedUnity is not null)
        {
            logger.LogInformation("Exporting Unity project to {Path}...", resolvedUnity);
            Directory.CreateDirectory(resolvedUnity);
            exportHandler.Export(gameData, resolvedUnity, LocalFileSystem.Instance);
        }

        logger.LogInformation("Export finished.");
        return 0;
    }

    private static bool PrepareOutputDirectory(ILogger logger, string? path, bool overwrite)
    {
        if (path is null || !Directory.Exists(path))
            return true;

        if (!Directory.EnumerateFileSystemEntries(path).Any())
            return true;

        if (!overwrite)
        {
            logger.LogError("Output directory is not empty (pass --overwrite to replace): {Path}", path);
            return false;
        }

        logger.LogInformation("Removing existing output directory {Path}", path);
        Directory.Delete(path, recursive: true);
        return true;
    }

    private static void ConfigureRipperLogging(string? logFilePath)
    {
        RipperLogger.Clear();
        RipperLogger.Add(new ConsoleLogger());
        if (!string.IsNullOrWhiteSpace(logFilePath))
        {
            var fullLogPath = Path.GetFullPath(logFilePath);
            var logDir = Path.GetDirectoryName(fullLogPath);
            if (!string.IsNullOrEmpty(logDir))
                Directory.CreateDirectory(logDir);

            RipperLogger.Add(new FileLogger(fullLogPath));
        }

        RipperLogger.LogSystemInformation("Sfm.AssetRipper");
    }
}
