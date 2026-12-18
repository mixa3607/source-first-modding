using AssetRipper.Export.Configuration;

namespace Sfm.AssetRipper.Pipeline;

internal sealed class RipperPipelineContext(FullConfiguration settings)
{
    private readonly Dictionary<string, object> _metrics = new(StringComparer.Ordinal);

    public FullConfiguration Settings { get; } = settings;

    public IReadOnlyDictionary<string, object> Metrics => _metrics;

    public void SetMetric(string key, object value) => _metrics[key] = value;

    public int IncrementCounter(string key, int delta = 1)
    {
        var next = _metrics.TryGetValue(key, out var existing) && existing is int current
            ? current + delta
            : delta;
        _metrics[key] = next;
        return next;
    }
}
