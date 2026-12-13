using BepInEx.Configuration;
#if SFM_MONO
using BepInEx.Unity.Mono;
using BepInEx.Unity.Mono.Bootstrap;
#else
using BepInEx.Unity.IL2CPP;
#endif

namespace Sfm.Mods.ConfigReloader;

internal sealed class ConfigChangeTracker
{
    private readonly Dictionary<ConfigFile, Dictionary<ConfigDefinition, string>> _snapshots = [];
    private readonly Dictionary<ConfigFile, string> _sourceNames = [];
    private bool _isReloading;
    private int _lastSyncedPluginCount = -1;

    public event Action<ConfigChangeRecord>? ExternalSettingChanged;

    public IReadOnlyList<ConfigTarget> GetTargets()
    {
        var targets = new List<ConfigTarget>();
        var seenPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        AddTarget("BepInEx", ConfigFile.CoreConfig, targets, seenPaths);

#if SFM_MONO
        var plugins = UnityChainloader.Instance.Plugins.Values
            .OrderBy(p => p.Metadata.Name, StringComparer.OrdinalIgnoreCase);

        foreach (var plugin in plugins)
        {
            if (plugin.Instance is BaseUnityPlugin basePlugin)
                AddTarget(plugin.Metadata.Name, basePlugin.Config, targets, seenPaths);
        }
#else
        var plugins = IL2CPPChainloader.Instance.Plugins.Values
            .OrderBy(p => p.Metadata.Name, StringComparer.OrdinalIgnoreCase);

        foreach (var plugin in plugins)
        {
            if (plugin.Instance is BasePlugin basePlugin)
                AddTarget(plugin.Metadata.Name, basePlugin.Config, targets, seenPaths);
        }
#endif

        return targets;
    }

    public void SyncSubscriptions(bool force = false)
    {
#if SFM_MONO
        var pluginCount = UnityChainloader.Instance.Plugins.Count;
#else
        var pluginCount = IL2CPPChainloader.Instance.Plugins.Count;
#endif
        if (!force && pluginCount == _lastSyncedPluginCount)
            return;

        _lastSyncedPluginCount = pluginCount;
        foreach (var target in GetTargets())
        {
            if (_sourceNames.ContainsKey(target.ConfigFile))
                continue;

            _sourceNames[target.ConfigFile] = target.SourceName;
            _snapshots[target.ConfigFile] = CaptureSnapshot(target.ConfigFile);
            target.ConfigFile.SettingChanged += OnConfigFileSettingChanged;
        }
    }

    public IReadOnlyList<ConfigChangeRecord> ReloadTarget(ConfigTarget target)
    {
        var previous = CaptureSnapshot(target.ConfigFile);
        var changes = new List<ConfigChangeRecord>();

        _isReloading = true;
        try
        {
            target.ConfigFile.Reload();
        }
        finally
        {
            _isReloading = false;
        }

        var updated = new Dictionary<ConfigDefinition, string>();
        foreach (var (definition, entry) in target.ConfigFile)
        {
            var newValue = SafeGetSerializedValue(entry);
            updated[definition] = newValue;

            if (previous.TryGetValue(definition, out var oldValue) &&
                !string.Equals(oldValue, newValue, StringComparison.Ordinal))
            {
                changes.Add(new ConfigChangeRecord(target.SourceName, definition.Section, definition.Key,
                    oldValue, newValue));
            }
        }

        _snapshots[target.ConfigFile] = updated;
        _sourceNames[target.ConfigFile] = target.SourceName;
        return changes;
    }

    public void DisposeSubscriptions()
    {
        foreach (var configFile in _sourceNames.Keys)
            configFile.SettingChanged -= OnConfigFileSettingChanged;

        _sourceNames.Clear();
        _snapshots.Clear();
        _lastSyncedPluginCount = -1;
    }

    private void OnConfigFileSettingChanged(object? sender, SettingChangedEventArgs e)
    {
        if (_isReloading)
            return;

        var entry = e.ChangedSetting;
        if (entry is null)
            return;

        var configFile = entry.ConfigFile;
        if (!_snapshots.TryGetValue(configFile, out var snapshot))
        {
            snapshot = [];
            _snapshots[configFile] = snapshot;
        }

        var newValue = SafeGetSerializedValue(entry);
        var oldValue = snapshot.TryGetValue(entry.Definition, out var prev) ? prev : string.Empty;
        snapshot[entry.Definition] = newValue;

        if (string.Equals(oldValue, newValue, StringComparison.Ordinal))
            return;

        var sourceName = _sourceNames.TryGetValue(configFile, out var name)
            ? name
            : Path.GetFileNameWithoutExtension(configFile.ConfigFilePath);

        ExternalSettingChanged?.Invoke(
            new ConfigChangeRecord(sourceName, entry.Definition.Section, entry.Definition.Key, oldValue, newValue));
    }

    private static void AddTarget(
        string sourceName,
        ConfigFile? configFile,
        List<ConfigTarget> targets,
        HashSet<string> seenPaths)
    {
        if (configFile is null || string.IsNullOrWhiteSpace(configFile.ConfigFilePath))
            return;

        string fullPath;
        try
        {
            fullPath = Path.GetFullPath(configFile.ConfigFilePath);
        }
        catch (Exception)
        {
            return;
        }

        if (seenPaths.Add(fullPath))
            targets.Add(new ConfigTarget(sourceName, configFile, fullPath));
    }

    private static Dictionary<ConfigDefinition, string> CaptureSnapshot(ConfigFile configFile)
    {
        var snapshot = new Dictionary<ConfigDefinition, string>();
        foreach (var (definition, entry) in configFile)
            snapshot[definition] = SafeGetSerializedValue(entry);

        return snapshot;
    }

    private static string SafeGetSerializedValue(ConfigEntryBase entry)
    {
        try
        {
            return entry.GetSerializedValue() ?? string.Empty;
        }
        catch (Exception)
        {
            return entry.BoxedValue?.ToString() ?? string.Empty;
        }
    }
}

internal readonly record struct ConfigTarget(string SourceName, ConfigFile ConfigFile, string FullPath);
