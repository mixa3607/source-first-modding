using System.Text.Json.Nodes;
using BepInEx.Logging;

namespace Sfm.Mods.RuntimeMcp;

internal sealed record RuntimeLogEntry(
    long Id,
    string TimestampUtc,
    string Level,
    string Source,
    string Message);

internal sealed class RuntimeLogBuffer : ILogListener
{
    private const int Capacity = 1000;

    private readonly object _gate = new();
    private readonly Queue<RuntimeLogEntry> _entries = new(Capacity);
    private List<RuntimeLogEntry>? _activeEvalCapture;
    private long _nextId = 1;
    private long _errorCount;
    private long _warningCount;

    public LogLevel LogLevelFilter => LogLevel.All;

    public void LogEvent(object sender, LogEventArgs eventArgs)
    {
        var level = NormalizeLevel(eventArgs.Level);
        var source = eventArgs.Source.SourceName;
        var message = eventArgs.Data?.ToString() ?? string.Empty;
        Append(source, level, message, eventArgs.Level);
    }

    public void RecordManual(string source, string level, string message) =>
        Append(source, level, message, LogLevel.Info);

    public void Dispose()
    {
    }

    public IDisposable BeginEvalCapture(out List<RuntimeLogEntry> captured)
    {
        var list = new List<RuntimeLogEntry>();
        lock (_gate)
        {
            _activeEvalCapture = list;
        }

        captured = list;
        return new CaptureScope(this);
    }

    public (long Errors, long Warnings, int Buffered) GetCounts()
    {
        lock (_gate)
        {
            return (_errorCount, _warningCount, _entries.Count);
        }
    }

    public JsonObject Query(int limit, string? levelFilter, string? textFilter, long? sinceId, bool clear)
    {
        var clampedLimit = Math.Clamp(limit, 1, Capacity);
        List<RuntimeLogEntry> snapshot;
        long nextId;
        long errors;
        long warnings;

        lock (_gate)
        {
            snapshot = [.. _entries];
            nextId = _nextId;
            errors = _errorCount;
            warnings = _warningCount;
            if (clear)
                _entries.Clear();
        }

        IEnumerable<RuntimeLogEntry> query = snapshot;
        if (sinceId.HasValue)
            query = query.Where(e => e.Id >= sinceId.Value);

        if (!string.IsNullOrWhiteSpace(levelFilter) &&
            !string.Equals(levelFilter, "all", StringComparison.OrdinalIgnoreCase))
        {
            var normalizedFilter = levelFilter.Trim();
            query = query.Where(e => MatchesLevel(e.Level, normalizedFilter));
        }

        if (!string.IsNullOrWhiteSpace(textFilter))
        {
            var needle = textFilter.Trim();
            query = query.Where(e =>
                e.Message.IndexOf(needle, StringComparison.OrdinalIgnoreCase) >= 0 ||
                e.Source.IndexOf(needle, StringComparison.OrdinalIgnoreCase) >= 0);
        }

        var matched = query.ToList();
        var slice = matched.Count > clampedLimit
            ? matched.Skip(matched.Count - clampedLimit).ToList()
            : matched;

        var logsArray = new JsonArray();
        foreach (var entry in slice)
        {
            logsArray.Add(new JsonObject
            {
                ["id"] = entry.Id,
                ["timestampUtc"] = entry.TimestampUtc,
                ["level"] = entry.Level,
                ["source"] = entry.Source,
                ["message"] = entry.Message,
            });
        }

        return new JsonObject
        {
            ["entries"] = logsArray,
            ["returnedCount"] = slice.Count,
            ["matchedCount"] = matched.Count,
            ["truncated"] = matched.Count > slice.Count,
            ["nextId"] = nextId,
            ["totalErrors"] = errors,
            ["totalWarnings"] = warnings,
        };
    }

    private void Append(string source, string level, string message, LogLevel rawLevel)
    {
        lock (_gate)
        {
            if ((rawLevel & (LogLevel.Error | LogLevel.Fatal)) != 0)
                _errorCount++;
            else if ((rawLevel & LogLevel.Warning) != 0)
                _warningCount++;

            var entry = new RuntimeLogEntry(
                _nextId++,
                DateTime.UtcNow.ToString("O"),
                level,
                source,
                message);

            if (_entries.Count >= Capacity)
                _entries.Dequeue();
            _entries.Enqueue(entry);
            _activeEvalCapture?.Add(entry);
        }
    }

    private void EndEvalCapture()
    {
        lock (_gate)
        {
            _activeEvalCapture = null;
        }
    }

    private static string NormalizeLevel(LogLevel level)
    {
        if ((level & LogLevel.Fatal) != 0)
            return "Fatal";
        if ((level & LogLevel.Error) != 0)
            return "Error";
        if ((level & LogLevel.Warning) != 0)
            return "Warning";
        if ((level & LogLevel.Debug) != 0)
            return "Debug";
        return "Info";
    }

    private static bool MatchesLevel(string entryLevel, string filter)
    {
        if (string.Equals(filter, "error", StringComparison.OrdinalIgnoreCase))
            return entryLevel is "Error" or "Fatal";
        if (string.Equals(filter, "warning", StringComparison.OrdinalIgnoreCase))
            return entryLevel is "Warning" or "Error" or "Fatal";
        return string.Equals(entryLevel, filter, StringComparison.OrdinalIgnoreCase);
    }

    private sealed class CaptureScope(RuntimeLogBuffer owner) : IDisposable
    {
        private readonly RuntimeLogBuffer _owner = owner;

        public void Dispose() => _owner.EndEvalCapture();
    }
}
