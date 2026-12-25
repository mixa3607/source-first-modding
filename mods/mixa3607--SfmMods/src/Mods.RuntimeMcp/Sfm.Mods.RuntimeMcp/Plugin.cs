extern alias JbAnnotations;
#if SFM_MONO
using System.Collections.Concurrent;
using System.Reflection;
#endif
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
    private readonly object _serverSync = new();
    private ScreenshotCaptureManager? _screenshots;
    private McpHttpServer? _server;

    private ConfigEntry<bool> _enabled = null!;
    private ConfigEntry<int> _port = null!;
    private ConfigEntry<bool> _forceRunInBackground = null!;
    private ConfigEntry<int> _maxRequestsPerFrame = null!;

#if SFM_MONO
    static Plugin()
    {
        RegisterPluginDirectoryAssemblyResolver();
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
#if SFM_MONO
        RegisterPluginDirectoryAssemblyResolver();
#endif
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
        _screenshots = new ScreenshotCaptureManager(PluginLog);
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
        lock (_serverSync)
        {
            if (_server is not null)
                return;

            McpHttpServer? created = null;
            try
            {
                _screenshots ??= new ScreenshotCaptureManager(PluginLog);
                created = new McpHttpServer(
                    _port.Value,
                    PluginLog,
                    _logBuffer,
                    _screenshots,
                    () => HostGameObject);
                created.Start();
                _server = created;
            }
            catch (Exception ex)
            {
                created?.Dispose();
                _server = null;
                PluginLog.LogError($"Failed to start Runtime MCP server on port {_port.Value}: {ex}");
            }
        }
    }

    private void StopServer()
    {
        McpHttpServer? server;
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

        McpHttpServer? server;
        lock (_serverSync)
        {
            server = _server;
        }

        server?.PumpMainThread(_maxRequestsPerFrame.Value);
    }

    private void OnShutdown()
    {
        StopServer();
        BepInEx.Logging.Logger.Listeners.Remove(_logBuffer);
        RuntimeStash.LoggerSource = null;
        RuntimeStash.LogBuffer = null;
    }

#if SFM_MONO
    private static int _resolverRegistered;
    private static readonly ConcurrentDictionary<string, Assembly> ResolvedPluginAssemblies =
        new(StringComparer.OrdinalIgnoreCase);

    [ThreadStatic]
    private static HashSet<string>? _resolvingAssemblies;

    private static void RegisterPluginDirectoryAssemblyResolver()
    {
        if (Interlocked.Exchange(ref _resolverRegistered, 1) != 0)
            return;

        var pluginDir = Path.GetDirectoryName(typeof(Plugin).Assembly.Location);
        if (string.IsNullOrEmpty(pluginDir))
            return;

        var fullPluginDir = Path.GetFullPath(pluginDir);
        var pluginDirWithSep = fullPluginDir.EndsWith(Path.DirectorySeparatorChar.ToString(), StringComparison.Ordinal) ||
                               fullPluginDir.EndsWith(Path.AltDirectorySeparatorChar.ToString(), StringComparison.Ordinal)
            ? fullPluginDir
            : fullPluginDir + Path.DirectorySeparatorChar;

        AppDomain.CurrentDomain.AssemblyResolve += (_, args) =>
            ResolvePluginDependency(fullPluginDir, pluginDirWithSep, args);
    }

    private static Assembly? ResolvePluginDependency(
        string pluginDir,
        string pluginDirWithSep,
        ResolveEventArgs args)
    {
        if (args.RequestingAssembly is { } requestingAssembly &&
            !IsAllowedRequestingAssembly(requestingAssembly, pluginDirWithSep))
        {
            return null;
        }

        var requestedName = args.Name;
        if (string.IsNullOrWhiteSpace(requestedName))
            return null;

        string? simpleName;
        try
        {
            simpleName = new AssemblyName(requestedName).Name;
        }
        catch (Exception ex) when (ex is ArgumentException or FileLoadException)
        {
            LogResolverError($"Invalid assembly name '{requestedName}' in AssemblyResolve: {ex.Message}");
            return null;
        }

        if (string.IsNullOrEmpty(simpleName) ||
            simpleName.EndsWith(".resources", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        if (ResolvedPluginAssemblies.TryGetValue(simpleName, out var cached))
            return cached;

        var resolving = _resolvingAssemblies ??= new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (!resolving.Add(simpleName))
            return null;

        try
        {
            var candidate = Path.Combine(pluginDir, simpleName + ".dll");
            if (File.Exists(candidate))
            {
                var alreadyLoaded = FindLoadedAssembly(simpleName);
                if (alreadyLoaded is not null)
                {
                    ResolvedPluginAssemblies[simpleName] = alreadyLoaded;
                    return alreadyLoaded;
                }

                try
                {
                    var loaded = Assembly.LoadFrom(candidate);
                    ResolvedPluginAssemblies[simpleName] = loaded;
                    return loaded;
                }
                catch (Exception ex)
                {
                    LogResolverError($"Failed to load plugin dependency '{candidate}' for '{requestedName}': {ex}");
                    return null;
                }
            }

            // System.Text.Json (netstandard2.0) references inbox facades omitted on netstandard2.1:
            // - System.Memory, System.Buffers, and System.Threading.Tasks.Extensions live in mscorlib.dll.
            // - System.Numerics.Vectors types (Vector<T> and Vector2/3/4/Matrix4x4) are forwarded by netstandard.dll.
            return simpleName switch
            {
                "System.Memory" or "System.Buffers" or "System.Threading.Tasks.Extensions"
                    => typeof(ReadOnlySpan<byte>).Assembly,
                "System.Numerics.Vectors"
                    => ResolveNetstandardAssembly(resolving, simpleName, requestedName),
                _ => null,
            };
        }
        finally
        {
            resolving.Remove(simpleName);
        }
    }

    private static bool IsAllowedRequestingAssembly(Assembly requestingAssembly, string pluginDirWithSep)
    {
        if (requestingAssembly == typeof(Plugin).Assembly)
            return true;

        if (requestingAssembly.IsDynamic)
            return false;

        string location;
        try
        {
            location = requestingAssembly.Location;
        }
        catch (NotSupportedException)
        {
            return false;
        }

        if (string.IsNullOrEmpty(location))
            return true;

        try
        {
            var fullPath = Path.GetFullPath(location);
            return fullPath.StartsWith(pluginDirWithSep, StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception)
        {
            return false;
        }
    }

    private static Assembly? FindLoadedAssembly(string simpleName)
    {
        foreach (var assembly in AppDomain.CurrentDomain.GetAssemblies())
        {
            var name = assembly.GetName().Name;
            if (string.IsNullOrEmpty(name) ||
                name.EndsWith(".resources", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (string.Equals(name, simpleName, StringComparison.OrdinalIgnoreCase))
                return assembly;
        }

        return null;
    }

    private static Assembly? ResolveNetstandardAssembly(
        HashSet<string> resolving,
        string simpleName,
        string requestedName)
    {
        var netstandard = FindLoadedAssembly("netstandard");
        if (netstandard is null && resolving.Add("netstandard"))
        {
            try
            {
                netstandard = Assembly.Load("netstandard");
            }
            catch (Exception ex)
            {
                LogResolverError($"Failed to load 'netstandard' for '{requestedName}': {ex.Message}");
            }
            finally
            {
                resolving.Remove("netstandard");
            }
        }

        if (netstandard is not null)
            ResolvedPluginAssemblies[simpleName] = netstandard;

        return netstandard;
    }

    private static void LogResolverError(string message)
    {
        if (RuntimeStash.LoggerSource is not null)
            RuntimeStash.LoggerSource.LogError(message);
        else
            Debug.LogError($"[{PluginInfo.Name}] {message}");
    }
#endif

#if !SFM_MONO
    private sealed class RuntimeMcpBehaviour : MonoBehaviour
    {
        internal static Plugin Owner = null!;

        private void Update() => Owner.OnUpdate();
        private void OnDestroy() => Owner.OnShutdown();
    }
#endif
}
