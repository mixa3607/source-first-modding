using AssetRipper.Import.Logging;
using Microsoft.Extensions.Logging;
using ILogger = Microsoft.Extensions.Logging.ILogger;
using IRipperLogger = AssetRipper.Import.Logging.ILogger;

namespace Sfm.AssetRipper.Services;

internal sealed class RipperLogBridge(ILogger logger) : IRipperLogger
{
    private readonly ILogger _logger = logger;

    public void Log(LogType type, LogCategory category, string message)
    {
        var level = (type, category) switch
        {
            (LogType.Error, _) => LogLevel.Error,
            (LogType.Warning, _) => LogLevel.Warning,
            (LogType.Info, LogCategory.ExportProgress) => LogLevel.Debug,
            (LogType.Info, _) => LogLevel.Information,
            (LogType.Debug, _) => LogLevel.Debug,
            (LogType.Verbose, _) => LogLevel.Trace,
            _ => LogLevel.Information,
        };

        _logger.Log(level, "[{Category}] {Message}", category, message);
    }

    public void BlankLine(int numLines)
    {
    }
}
