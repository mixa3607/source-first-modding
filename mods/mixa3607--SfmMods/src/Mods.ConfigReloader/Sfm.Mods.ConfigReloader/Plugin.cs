using BepInEx;
using BepInEx.Configuration;
using BepInEx.Logging;
#if SFM_MONO
using BepInEx.Unity.Mono;
#else
using BepInEx.Unity.IL2CPP;
#endif
using UnityEngine;

namespace Sfm.Mods.ConfigReloader;

/// <summary>
///     Watches BepInEx .cfg files, reloads changed settings on the fly, and shows an in-game notification.
/// </summary>
[BepInPlugin(PluginInfo.Guid, PluginInfo.Name, PluginInfo.Version)]
#if SFM_MONO
public sealed class Plugin : BaseUnityPlugin
#else
public sealed class Plugin : BasePlugin
#endif
{
    private readonly ConfigChangeTracker _tracker = new();
    private readonly NotificationOverlay _overlay = new();
    private readonly List<string> _readyPaths = [];
    private ConfigFileWatcher? _watcher;

    private ConfigEntry<bool> _enabled = null!;
    private ConfigEntry<bool> _autoWatch = null!;
    private ConfigEntry<KeyCode> _reloadKey = null!;
    private ConfigEntry<int> _debounceMs = null!;
    private ConfigEntry<bool> _showNotifications = null!;
    private ConfigEntry<float> _notificationDuration = null!;
    private ConfigEntry<int> _maxVisibleItems = null!;
    private ConfigEntry<bool> _notifyOnCodeChanges = null!;

#if SFM_MONO
    private ManualLogSource PluginLog => Logger;

    private void Awake()
    {
        Initialize();
    }

    private void Start() => OnStart();
    private void Update() => OnUpdate();
    private void OnGUI() => OnDrawGui();
    private void OnDestroy() => OnShutdown();
#else
    private ManualLogSource PluginLog => Log;

    /// <inheritdoc />
    public override void Load()
    {
        Initialize();
        ConfigReloaderBehaviour.Owner = this;
        AddComponent<ConfigReloaderBehaviour>();
    }
#endif

    private void Initialize()
    {
        _enabled = Config.Bind("General", "Enabled", true,
            "Enable hot-reloading of BepInEx .cfg files.");
        _autoWatch = Config.Bind("General", "AutoWatch", true,
            "Automatically reload .cfg files when edited on disk.");
        _reloadKey = Config.Bind("General", "ReloadKey", KeyCode.F6,
            "Hotkey to force reload all loaded .cfg files (None to disable).");
        _debounceMs = Config.Bind("General", "DebounceMs", 250,
            "Delay in milliseconds after a file edit before reloading.");

        _showNotifications = Config.Bind("Notifications", "ShowNotifications", true,
            "Show an in-game notification when config settings change.");
        _notificationDuration = Config.Bind("Notifications", "DurationSeconds", 4.5f,
            "How long the notification remains visible.");
        _maxVisibleItems = Config.Bind("Notifications", "MaxVisibleItems", 8,
            "Maximum number of changed settings shown in the notification.");
        _notifyOnCodeChanges = Config.Bind("Notifications", "NotifyOnCodeChanges", false,
            "Also notify when a plugin changes a ConfigEntry from code.");

        _tracker.ExternalSettingChanged += OnExternalSettingChanged;
        _watcher = new ConfigFileWatcher(Paths.ConfigPath)
        {
            DebounceMs = _debounceMs.Value,
        };
        _debounceMs.SettingChanged += (_, _) =>
        {
            if (_watcher is not null)
                _watcher.DebounceMs = _debounceMs.Value;
        };

        PluginLog.LogInfo($"{PluginInfo.Name} {PluginInfo.Version} loaded; " +
                          $"AutoWatch={_autoWatch.Value}, ReloadKey={_reloadKey.Value}");
    }

    private void OnStart()
    {
        _tracker.SyncSubscriptions();
    }

    private void OnUpdate()
    {
        _overlay.Tick(Time.unscaledDeltaTime);

        if (!_enabled.Value)
        {
            _watcher?.ClearPending();
            return;
        }

        if (_notifyOnCodeChanges.Value)
            _tracker.SyncSubscriptions();

        if (_reloadKey.Value != KeyCode.None && UnityInput.Current.GetKeyDown(_reloadKey.Value))
            ReloadAll(true);

        if (_autoWatch.Value && _watcher is not null)
        {
            _watcher.DrainReadyPaths(_readyPaths);
            if (_readyPaths.Count > 0)
                ReloadPaths(_readyPaths);
        }
        else
        {
            _watcher?.ClearPending();
        }
    }

    private void OnDrawGui()
    {
        if (!_showNotifications.Value)
            return;

        _overlay.Draw(_maxVisibleItems.Value);
    }

    private void OnShutdown()
    {
        _tracker.ExternalSettingChanged -= OnExternalSettingChanged;
        _tracker.DisposeSubscriptions();
        _watcher?.Dispose();
        _watcher = null;
    }

    private void OnExternalSettingChanged(ConfigChangeRecord change)
    {
        if (!_enabled.Value || !_notifyOnCodeChanges.Value)
            return;

        PluginLog.LogInfo($"Setting changed in memory: {change.FormatDisplayLine()}");
        if (_showNotifications.Value)
            _overlay.ShowChanges([change,], _notificationDuration.Value);
    }

    private void ReloadAll(bool manual)
    {
        var targets = _tracker.GetTargets();
        var allChanges = new List<ConfigChangeRecord>();

        foreach (var target in targets)
        {
            try
            {
                allChanges.AddRange(_tracker.ReloadTarget(target));
            }
            catch (Exception ex)
            {
                PluginLog.LogWarning($"Failed to reload {target.FullPath}: {ex.Message}");
            }
        }

        ReportReloadChanges(allChanges, manual);
    }

    private void ReloadPaths(IReadOnlyList<string> paths)
    {
        var targets = _tracker.GetTargets();
        var byPath = new Dictionary<string, ConfigTarget>(StringComparer.OrdinalIgnoreCase);
        foreach (var target in targets)
            byPath[target.FullPath] = target;

        var allChanges = new List<ConfigChangeRecord>();

        foreach (var path in paths)
        {
            if (!byPath.TryGetValue(path, out var target))
            {
                _watcher?.ClearRetry(path);
                continue;
            }

            try
            {
                allChanges.AddRange(_tracker.ReloadTarget(target));
                _watcher?.ClearRetry(path);
            }
            catch (IOException ex)
            {
                if (_watcher?.TryScheduleRetry(path) != true)
                    PluginLog.LogWarning($"Failed to reload {path} after retries: {ex.Message}");
            }
            catch (Exception ex)
            {
                _watcher?.ClearRetry(path);
                PluginLog.LogWarning($"Failed to reload {path}: {ex.Message}");
            }
        }

        ReportReloadChanges(allChanges, false);
    }

    private void ReportReloadChanges(List<ConfigChangeRecord> changes, bool manual)
    {
        if (changes.Count > 0)
        {
            foreach (var change in changes)
                PluginLog.LogInfo($"Reloaded: {change.FormatDisplayLine()}");

            if (_showNotifications.Value)
                _overlay.ShowChanges(changes, _notificationDuration.Value);
        }
        else if (manual)
        {
            PluginLog.LogInfo("Manual config reload: no changes detected.");
            if (_showNotifications.Value)
                _overlay.ShowStatus("Configs reloaded: no changes", 2.0f);
        }
    }

#if !SFM_MONO
    private sealed class ConfigReloaderBehaviour : MonoBehaviour
    {
        internal static Plugin Owner = null!;

        private void Start() => Owner.OnStart();
        private void Update() => Owner.OnUpdate();
        private void OnGUI() => Owner.OnDrawGui();
        private void OnDestroy() => Owner.OnShutdown();
    }
#endif
}
