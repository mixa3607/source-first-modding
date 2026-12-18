using AssetRipper.Export.Configuration;

namespace Sfm.AssetRipper.Pipeline;

internal sealed class RipperPipelineContext(FullConfiguration settings, bool exportUnityProject)
{
    private readonly Dictionary<string, object> _metrics = new(StringComparer.Ordinal);
    private readonly Dictionary<Type, object> _state = new();

    public FullConfiguration Settings { get; } = settings;

    public bool ExportUnityProject { get; } = exportUnityProject;

    public IReadOnlyDictionary<string, object> Metrics => _metrics;

    public void SetState<T>(T value) where T : class => _state[typeof(T)] = value;

    public T? GetState<T>() where T : class =>
        _state.TryGetValue(typeof(T), out var value) ? (T)value : null;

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
