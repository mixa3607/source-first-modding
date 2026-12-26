extern alias JbAnnotations;
using BepInEx;
using BepInEx.Configuration;
using BepInEx.Logging;
using JbAnnotations::JetBrains.Annotations;
#if SFM_MONO
using BepInEx.Unity.Mono;
#else
using BepInEx.Unity.IL2CPP;
#endif
using UnityEngine;

namespace Sfm.Mods.RuntimeControl;

/// <summary>
///     Headless loopback HTTP runtime control server for inspecting live Unity status, reading buffered logs,
///     capturing screenshots, and executing host-compiled Roslyn C# snippets on Unity's main thread.
/// </summary>
[UsedImplicitly]
[BepInPlugin(PluginInfo.Guid, PluginInfo.Name, PluginInfo.Version)]
#if SFM_MONO
public sealed class Plugin : BaseUnityPlugin
#else
public sealed class Plugin : BasePlugin
#endif
{
    private readonly RuntimeLogBuffer _logBuffer = new();
    private readonly object _serverSync = new();
    private RuntimeHttpServer? _server;

    private ConfigEntry<bool> _enabled = null!;
    private ConfigEntry<int> _port = null!;
    private ConfigEntry<bool> _forceRunInBackground = null!;
    private ConfigEntry<int> _maxRequestsPerFrame = null!;
    private EventHandler? _enabledChangedHandler;

#if SFM_MONO
    static Plugin()
    {
        MonoAssemblyResolver.Register();
    }
#endif

#if SFM_MONO
    private ManualLogSource PluginLog => Logger;
    private GameObject HostGameObject => gameObject;

    private void Awake() => Initialize();
    private void Update() => OnUpdate();
    private void OnDestroy() => OnShutdown();
#else
    private ManualLogSource PluginLog => Log;
    private RuntimeControlBehaviour? _behaviour;
    private GameObject HostGameObject => _behaviour != null ? _behaviour.gameObject : null!;

    /// <inheritdoc />
    public override void Load()
    {
        RuntimeControlBehaviour.Owner = this;
        Initialize();
        _behaviour = AddComponent<RuntimeControlBehaviour>();
    }

    /// <inheritdoc />
    public override bool Unload()
    {
        OnShutdown();
        return base.Unload();
    }
#endif

    private void Initialize()
    {
        _enabled = Config.Bind("RuntimeControl", "Enabled", true,
            "Start the loopback HTTP runtime control server on game launch.");
        _port = Config.Bind("RuntimeControl", "Port", 0,
            "Loopback TCP port (0 = auto-select a free ephemeral port; written to BepInEx/cache/sfm-runtime-control.json).");
        _forceRunInBackground = Config.Bind("RuntimeControl", "ForceRunInBackground", true,
            "Keep Application.runInBackground enabled so Unity pumps runtime control calls while unfocused.");
        _maxRequestsPerFrame = Config.Bind("RuntimeControl", "MaxRequestsPerFrame", 8,
            "Maximum queued runtime control requests executed per Unity Update frame.");

        RuntimeStash.LoggerSource = PluginLog;
        RuntimeStash.LogBuffer = _logBuffer;
        BepInEx.Logging.Logger.Listeners.Add(_logBuffer);

        if (_forceRunInBackground.Value)
            Application.runInBackground = true;

        if (_enabled.Value)
            StartServer();

        _enabledChangedHandler = (_, _) =>
        {
            if (_enabled.Value)
                StartServer();
            else
                StopServer();
        };
        _enabled.SettingChanged += _enabledChangedHandler;
    }

    private void StartServer()
    {
        lock (_serverSync)
        {
            if (_server is not null)
                return;

            RuntimeHttpServer? created = null;
            try
            {
                created = new RuntimeHttpServer(
                    _port.Value,
                    PluginLog,
                    _logBuffer,
                    () => HostGameObject);
                created.Start();
                _server = created;
            }
            catch (Exception ex)
            {
                created?.Dispose();
                _server = null;
                PluginLog.LogError($"Failed to start RuntimeControl server on port {_port.Value}: {ex}");
            }
        }
    }

    private void StopServer()
    {
        RuntimeHttpServer? server;
        lock (_serverSync)
        {
            server = _server;
            _server = null;
        }

        server?.Dispose();
    }

    private void OnUpdate()
    {
        if (_forceRunInBackground.Value && !Application.runInBackground)
            Application.runInBackground = true;

        RuntimeHttpServer? server;
        lock (_serverSync)
        {
            server = _server;
        }

        server?.PumpMainThread(_maxRequestsPerFrame.Value);
    }

    private void OnShutdown()
    {
        if (_enabledChangedHandler is not null)
        {
            _enabled.SettingChanged -= _enabledChangedHandler;
            _enabledChangedHandler = null;
        }

        StopServer();
        BepInEx.Logging.Logger.Listeners.Remove(_logBuffer);
        RuntimeStash.LoggerSource = null;
        RuntimeStash.LogBuffer = null;
    }

#if !SFM_MONO
    private sealed class RuntimeControlBehaviour : MonoBehaviour
    {
        internal static Plugin Owner = null!;

        private void Update() => Owner.OnUpdate();
        private void OnDestroy() => Owner.OnShutdown();
    }
#endif
}
