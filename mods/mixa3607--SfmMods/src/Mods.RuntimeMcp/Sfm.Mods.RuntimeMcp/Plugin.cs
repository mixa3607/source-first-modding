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

namespace Sfm.Mods.RuntimeMcp;

/// <summary>
///     Headless loopback Streamable HTTP MCP bridge for inspecting live Unity state, capturing screenshots,
///     and executing host-compiled Roslyn C# snippets on Unity's main thread.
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
    private readonly ScreenshotCaptureManager _screenshots = new();
    private McpHttpServer? _server;

    private ConfigEntry<bool> _enabled = null!;
    private ConfigEntry<int> _port = null!;
    private ConfigEntry<bool> _forceRunInBackground = null!;
    private ConfigEntry<int> _maxRequestsPerFrame = null!;

#if SFM_MONO
    private ManualLogSource PluginLog => Logger;
    private GameObject HostGameObject => gameObject;

    private void Awake() => Initialize();
    private void Update() => OnUpdate();
    private void OnDestroy() => OnShutdown();
#else
    private ManualLogSource PluginLog => Log;
    private RuntimeMcpBehaviour? _behaviour;
    private GameObject HostGameObject => _behaviour != null ? _behaviour.gameObject : null!;

    /// <inheritdoc />
    public override void Load()
    {
        RuntimeMcpBehaviour.Owner = this;
        _behaviour = AddComponent<RuntimeMcpBehaviour>();
        Initialize();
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
        _enabled = Config.Bind("MCP", "Enabled", true,
            "Start the loopback Streamable HTTP MCP server on game launch.");
        _port = Config.Bind("MCP", "Port", 17891,
            "Loopback TCP port for the Streamable HTTP MCP endpoint (http://127.0.0.1:<Port>/mcp).");
        _forceRunInBackground = Config.Bind("MCP", "ForceRunInBackground", true,
            "Keep Application.runInBackground enabled so Unity pumps MCP calls while unfocused.");
        _maxRequestsPerFrame = Config.Bind("MCP", "MaxRequestsPerFrame", 8,
            "Maximum queued MCP tool calls executed per Unity Update frame.");

        RuntimeStash.LoggerSource = PluginLog;
        RuntimeStash.LogBuffer = _logBuffer;
        BepInEx.Logging.Logger.Listeners.Add(_logBuffer);

        if (_forceRunInBackground.Value)
            Application.runInBackground = true;

        if (_enabled.Value)
            StartServer();

        _enabled.SettingChanged += (_, _) =>
        {
            if (_enabled.Value)
                StartServer();
            else
                StopServer();
        };
    }

    private void StartServer()
    {
        if (_server is not null)
            return;

        try
        {
            _server = new McpHttpServer(
                _port.Value,
                PluginLog,
                _logBuffer,
                _screenshots,
                () => HostGameObject);
            _server.Start();
        }
        catch (Exception ex)
        {
            _server?.Dispose();
            _server = null;
            PluginLog.LogError($"Failed to start Runtime MCP server on port {_port.Value}: {ex.Message}");
        }
    }

    private void StopServer()
    {
        _server?.Dispose();
        _server = null;
    }

    private void OnUpdate()
    {
        if (_forceRunInBackground.Value && !Application.runInBackground)
            Application.runInBackground = true;

        _server?.PumpMainThread(_maxRequestsPerFrame.Value);
    }

    private void OnShutdown()
    {
        StopServer();
        BepInEx.Logging.Logger.Listeners.Remove(_logBuffer);
        RuntimeStash.LoggerSource = null;
        RuntimeStash.LogBuffer = null;
    }

#if !SFM_MONO
    private sealed class RuntimeMcpBehaviour : MonoBehaviour
    {
        internal static Plugin Owner = null!;

        private void Update() => Owner.OnUpdate();
        private void OnDestroy() => Owner.OnShutdown();
    }
#endif
}
