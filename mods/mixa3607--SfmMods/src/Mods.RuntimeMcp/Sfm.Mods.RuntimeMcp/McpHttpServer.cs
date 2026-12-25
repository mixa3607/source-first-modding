using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using System.Text.Json.Nodes;
using BepInEx.Logging;
using UnityEngine;

namespace Sfm.Mods.RuntimeMcp;

internal readonly record struct McpToolOutcome(bool IsError, JsonArray Content)
{
    public static McpToolOutcome Success(JsonNode? payload, JsonArray? customContent = null)
    {
        var content = customContent ??
        [
            new JsonObject
            {
                ["type"] = "text",
                ["text"] = payload?.ToJsonString() ?? "null",
            },
        ];
        return new McpToolOutcome(IsError: false, content);
    }

    public static McpToolOutcome Failure(string message) =>
        new(
            IsError: true,
            [
                new JsonObject
                {
                    ["type"] = "text",
                    ["text"] = message,
                },
            ]);
}

internal sealed class McpHttpServer : IDisposable
{
    private const int MainThreadTimeoutMs = 30_000;

    private static readonly string[] SupportedProtocolVersions =
    [
        "2025-11-25",
        "2025-06-18",
        "2025-03-26",
        "2024-11-05",
    ];

    private readonly int _port;
    private readonly ManualLogSource _log;
    private readonly RuntimeLogBuffer _logBuffer;
    private readonly ScreenshotCaptureManager _screenshots;
    private readonly Func<GameObject> _hostObjectProvider;
    private readonly ConcurrentQueue<PendingToolCall> _mainThreadQueue = new();
    private readonly ConcurrentDictionary<TcpClient, byte> _activeClients = new();

    private TcpListener? _listener;
    private Thread? _acceptThread;
    private volatile bool _running;
    private int _disposed;

    public McpHttpServer(
        int port,
        ManualLogSource log,
        RuntimeLogBuffer logBuffer,
        ScreenshotCaptureManager screenshots,
        Func<GameObject> hostObjectProvider)
    {
        _port = port;
        _log = log;
        _logBuffer = logBuffer;
        _screenshots = screenshots;
        _hostObjectProvider = hostObjectProvider;
    }

    public void Start()
    {
        if (_running)
            return;

        _listener = new TcpListener(IPAddress.Loopback, _port);
        _listener.Start();
        _running = true;

        _acceptThread = new Thread(AcceptLoop)
        {
            Name = "Sfm.RuntimeMcp.Accept",
            IsBackground = true,
        };
        _acceptThread.Start();
        _log.LogInfo($"Runtime MCP server listening on http://127.0.0.1:{_port}/mcp");
    }

    public void PumpMainThread(int maxRequests)
    {
        var budget = Math.Max(1, maxRequests);
        for (var i = 0; i < budget && _mainThreadQueue.TryDequeue(out var pending); i++)
        {
            if (pending.IsCancelled)
                continue;

            ExecuteToolOnMainThread(pending);
        }

        _screenshots.Tick();
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;

        _running = false;

        try
        {
            _listener?.Stop();
        }
        catch (Exception ex) when (ex is SocketException or ObjectDisposedException)
        {
            // Expected listener shutdown races.
        }
        catch (Exception ex)
        {
            _log.LogWarning($"Runtime MCP listener shutdown error: {ex}");
        }

        foreach (var client in _activeClients.Keys)
            CloseQuietly(client, "client teardown error during shutdown");

        _activeClients.Clear();

        while (_mainThreadQueue.TryDequeue(out var queued))
            queued.Complete(McpToolOutcome.Failure("Runtime MCP server stopped."));

        _screenshots.CancelAll();
    }

    private void CloseQuietly(TcpClient client, string context)
    {
        try
        {
            client.Close();
        }
        catch (Exception ex) when (ex is SocketException or ObjectDisposedException or IOException)
        {
            // Expected socket close races.
        }
        catch (Exception ex)
        {
            _log.LogWarning($"Runtime MCP {context}: {ex}");
        }
    }

    private void AcceptLoop()
    {
        while (_running && _listener is not null)
        {
            TcpClient client;
            try
            {
                client = _listener.AcceptTcpClient();
            }
            catch (SocketException) when (!_running)
            {
                break;
            }
            catch (ObjectDisposedException)
            {
                break;
            }
            catch (Exception ex)
            {
                if (!_running)
                    break;
                _log.LogError($"Runtime MCP accept loop error: {ex}");
                Thread.Sleep(50);
                continue;
            }

            if (!_running)
            {
                CloseQuietly(client, "client close during shutdown");
                break;
            }

            _activeClients[client] = 0;
            if (!_running)
            {
                _activeClients.TryRemove(client, out _);
                CloseQuietly(client, "client close during shutdown");
                break;
            }

            ThreadPool.QueueUserWorkItem(_ =>
            {
                try
                {
                    HandleClient(client);
                }
                catch (Exception ex)
                {
                    _log.LogError($"Runtime MCP worker error: {ex}");
                    _activeClients.TryRemove(client, out var _);
                    CloseQuietly(client, "client close error");
                }
            });
        }
    }

    private void HandleClient(TcpClient client)
    {
        try
        {
            client.NoDelay = true;
            client.ReceiveTimeout = MainThreadTimeoutMs;
            client.SendTimeout = MainThreadTimeoutMs;

            using var stream = client.GetStream();
            if (!McpHttpCodec.TryReadHttpRequest(stream, out var request, out var statusCode, out var errorMessage))
            {
                McpHttpCodec.WriteJsonResponse(stream, statusCode, new JsonObject { ["error"] = errorMessage });
                return;
            }

            if (string.Equals(request.Path, "/health", StringComparison.Ordinal))
            {
                if (!string.Equals(request.Method, "GET", StringComparison.OrdinalIgnoreCase))
                {
                    McpHttpCodec.WritePlainResponse(stream, 405, "Method Not Allowed", string.Empty);
                    return;
                }

                McpHttpCodec.WriteJsonResponse(stream, 200, new JsonObject
                {
                    ["ok"] = true,
                    ["status"] = "running",
                });
                return;
            }

            if (!string.Equals(request.Path, "/mcp", StringComparison.Ordinal))
            {
                McpHttpCodec.WritePlainResponse(stream, 404, "Not Found", string.Empty);
                return;
            }

            if (string.Equals(request.Method, "DELETE", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(request.Method, "OPTIONS", StringComparison.OrdinalIgnoreCase))
            {
                McpHttpCodec.WritePlainResponse(stream, 204, "No Content", string.Empty);
                return;
            }

            if (!string.Equals(request.Method, "POST", StringComparison.OrdinalIgnoreCase))
            {
                McpHttpCodec.WritePlainResponse(stream, 405, "Method Not Allowed", string.Empty);
                return;
            }

            HandleRpcPost(stream, request.Body);
        }
        catch (Exception ex) when (ex is IOException or SocketException or ObjectDisposedException)
        {
            // Peer closed or timed out.
        }
        catch (Exception ex)
        {
            _log.LogError($"Runtime MCP client error: {ex}");
        }
        finally
        {
            _activeClients.TryRemove(client, out _);
            CloseQuietly(client, "client close error");
        }
    }

    private void HandleRpcPost(NetworkStream stream, byte[] bodyBytes)
    {
        var span = bodyBytes.AsSpan();
        if (span.Length >= 3 && span[0] == 0xEF && span[1] == 0xBB && span[2] == 0xBF)
            span = span[3..];

        JsonDocument doc;
        try
        {
            doc = JsonDocument.Parse(span.ToArray());
        }
        catch (JsonException ex)
        {
            McpHttpCodec.WriteJsonResponse(stream, 400, McpHttpCodec.BuildRpcError(idNode: null, -32700, $"Invalid JSON: {ex.Message}"));
            return;
        }

        using (doc)
        {
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                McpHttpCodec.WriteJsonResponse(stream, 400, McpHttpCodec.BuildRpcError(idNode: null, -32600, "Expected JSON-RPC 2.0 request object."));
                return;
            }

            var hasId = root.TryGetProperty("id", out var idElement);
            var idNode = hasId ? McpHttpCodec.CloneElementToNode(idElement) : null;

            if (!root.TryGetProperty("method", out var methodElement) || methodElement.ValueKind != JsonValueKind.String)
            {
                McpHttpCodec.WriteJsonResponse(stream, 400, McpHttpCodec.BuildRpcError(idNode, -32600, "Missing string 'method' property."));
                return;
            }

            var method = methodElement.GetString()!;
            var hasParams = root.TryGetProperty("params", out var paramsElement) && paramsElement.ValueKind == JsonValueKind.Object;

            if (!hasId || method.StartsWith("notifications/", StringComparison.Ordinal))
            {
                McpHttpCodec.WritePlainResponse(stream, 202, "Accepted", string.Empty);
                return;
            }

            switch (method)
            {
                case "initialize":
                {
                    var requestedVersion = hasParams &&
                                           paramsElement.TryGetProperty("protocolVersion", out var pv) &&
                                           pv.ValueKind == JsonValueKind.String
                        ? pv.GetString()
                        : null;
                    var negotiated = requestedVersion is not null && SupportedProtocolVersions.Contains(requestedVersion, StringComparer.Ordinal)
                        ? requestedVersion
                        : "2025-03-26";

                    McpHttpCodec.WriteJsonResponse(stream, 200, McpHttpCodec.BuildRpcSuccess(idNode, new JsonObject
                    {
                        ["protocolVersion"] = negotiated,
                        ["capabilities"] = new JsonObject
                        {
                            ["tools"] = new JsonObject(),
                        },
                        ["serverInfo"] = new JsonObject
                        {
                            ["name"] = "sfm-runtime-mcp",
                            ["version"] = PluginInfo.Version,
                        },
                    }));
                    return;
                }
                case "ping":
                {
                    McpHttpCodec.WriteJsonResponse(stream, 200, McpHttpCodec.BuildRpcSuccess(idNode, new JsonObject()));
                    return;
                }
                case "tools/list":
                {
                    McpHttpCodec.WriteJsonResponse(stream, 200, McpHttpCodec.BuildRpcSuccess(idNode, new JsonObject
                    {
                        ["tools"] = McpToolCatalog.BuildToolsList(),
                    }));
                    return;
                }
                case "tools/call":
                {
                    if (!hasParams ||
                        !paramsElement.TryGetProperty("name", out var nameElem) ||
                        nameElem.ValueKind != JsonValueKind.String ||
                        string.IsNullOrWhiteSpace(nameElem.GetString()))
                    {
                        McpHttpCodec.WriteJsonResponse(stream, 200, McpHttpCodec.BuildRpcError(idNode, -32602, "Missing tool 'name' in tools/call params."));
                        return;
                    }

                    var toolName = nameElem.GetString()!;
                    var argsJson = paramsElement.TryGetProperty("arguments", out var argsElem) && argsElem.ValueKind == JsonValueKind.Object
                        ? argsElem.GetRawText()
                        : "{}";

                    if (!_running)
                    {
                        McpHttpCodec.WriteJsonResponse(stream, 200, McpHttpCodec.BuildRpcError(idNode, -32000, "Runtime MCP server stopped."));
                        return;
                    }

                    using var pending = new PendingToolCall(toolName, argsJson);
                    _mainThreadQueue.Enqueue(pending);

                    if (!_running)
                    {
                        pending.Complete(McpToolOutcome.Failure("Runtime MCP server stopped."));
                    }

                    if (!pending.Wait(MainThreadTimeoutMs))
                    {
                        pending.Cancel();
                        McpHttpCodec.WriteJsonResponse(stream, 200, McpHttpCodec.BuildRpcError(
                            idNode,
                            -32000,
                            $"Timed out after {MainThreadTimeoutMs}ms waiting for Unity's main thread."));
                        return;
                    }

                    var outcome = pending.Outcome;
                    McpHttpCodec.WriteJsonResponse(stream, 200, McpHttpCodec.BuildRpcSuccess(idNode, new JsonObject
                    {
                        ["content"] = outcome.Content,
                        ["isError"] = outcome.IsError,
                    }));
                    return;
                }
                default:
                {
                    McpHttpCodec.WriteJsonResponse(stream, 200, McpHttpCodec.BuildRpcError(idNode, -32601, $"Method not found: {method}"));
                    return;
                }
            }
        }
    }

    private void ExecuteToolOnMainThread(PendingToolCall pending)
    {
        try
        {
            using var argsDoc = JsonDocument.Parse(pending.ArgumentsJson);
            var args = argsDoc.RootElement;

            switch (pending.ToolName)
            {
                case "get_status":
                {
                    var payload = UnityObjectInspector.BuildStatus(_hostObjectProvider(), _logBuffer);
                    pending.Complete(McpToolOutcome.Success(payload));
                    return;
                }
                case "get_logs":
                {
                    var limit = McpHttpCodec.GetInt(args, "limit") ?? 50;
                    var level = McpHttpCodec.GetString(args, "level");
                    var filter = McpHttpCodec.GetString(args, "filter");
                    var sinceId = McpHttpCodec.GetLong(args, "since_id");
                    var clear = McpHttpCodec.GetBool(args, "clear") ?? false;
                    var payload = _logBuffer.Query(limit, level, filter, sinceId, clear);
                    pending.Complete(McpToolOutcome.Success(payload));
                    return;
                }
                case "list_scenes":
                {
                    var includeUnloaded = McpHttpCodec.GetBool(args, "include_unloaded") ?? false;
                    var payload = UnityObjectInspector.ListScenes(_hostObjectProvider(), includeUnloaded);
                    pending.Complete(McpToolOutcome.Success(payload));
                    return;
                }
                case "search_objects":
                {
                    var payload = UnityObjectInspector.SearchObjects(
                        query: McpHttpCodec.GetString(args, "query"),
                        pathFilter: McpHttpCodec.GetString(args, "path"),
                        requestedType: McpHttpCodec.GetString(args, "type"),
                        sceneFilter: McpHttpCodec.GetString(args, "scene"),
                        includeInactive: McpHttpCodec.GetBool(args, "include_inactive") ?? true,
                        exact: McpHttpCodec.GetBool(args, "exact") ?? false,
                        limit: McpHttpCodec.GetInt(args, "limit") ?? 50);
                    pending.Complete(McpToolOutcome.Success(payload));
                    return;
                }
                case "inspect_object":
                {
                    var payload = UnityObjectInspector.InspectObject(
                        instanceId: McpHttpCodec.GetInt(args, "instance_id"),
                        hierarchyPath: McpHttpCodec.GetString(args, "hierarchy_path"),
                        stashKey: McpHttpCodec.GetString(args, "stash_key"),
                        componentSelector: McpHttpCodec.GetString(args, "component"),
                        includeNonPublic: McpHttpCodec.GetBool(args, "include_non_public") ?? false,
                        maxChildren: McpHttpCodec.GetInt(args, "max_children") ?? 50,
                        maxMembers: McpHttpCodec.GetInt(args, "max_members") ?? 100);
                    pending.Complete(McpToolOutcome.Success(payload));
                    return;
                }
                case "capture_screenshot":
                {
                    var outputPath = McpHttpCodec.GetString(args, "output_path");
                    var superSize = McpHttpCodec.GetInt(args, "super_size") ?? 1;
                    var returnImage = McpHttpCodec.GetBool(args, "return_image") ?? true;
                    _screenshots.StartCapture(outputPath, superSize, returnImage, pending.Complete);
                    return;
                }
                case "execute_csharp":
                {
                    var assemblyBase64 = McpHttpCodec.GetString(args, "assembly_base64");
                    var entryType = McpHttpCodec.GetString(args, "entry_type");
                    var entryMethod = McpHttpCodec.GetString(args, "entry_method");
                    if (string.IsNullOrEmpty(assemblyBase64) || string.IsNullOrEmpty(entryType) || string.IsNullOrEmpty(entryMethod))
                    {
                        pending.Complete(McpToolOutcome.Failure(
                            "Missing precompiled Roslyn payload ('assembly_base64', 'entry_type', 'entry_method'). Invoke execute_csharp through mcp-bridge or compile first via 'sfm-tools profile compile-eval'."));
                        return;
                    }

                    var pdbBase64 = McpHttpCodec.GetString(args, "pdb_base64");
                    var sourceFile = McpHttpCodec.GetString(args, "source_file");
                    var payload = RuntimeEvalExecutor.ExecutePrecompiled(
                        assemblyBase64,
                        pdbBase64,
                        entryType,
                        entryMethod,
                        sourceFile,
                        _logBuffer);
                    pending.Complete(McpToolOutcome.Success(payload));
                    return;
                }
                default:
                {
                    pending.Complete(McpToolOutcome.Failure($"Unknown tool: {pending.ToolName}"));
                    return;
                }
            }
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException)
        {
            _log.LogWarning($"Runtime MCP tool '{pending.ToolName}' failed: {ex.GetType().Name}: {ex.Message}");
            pending.Complete(McpToolOutcome.Failure($"{ex.GetType().Name}: {ex.Message}"));
        }
        catch (Exception ex)
        {
            _log.LogError($"Runtime MCP tool '{pending.ToolName}' encountered an unexpected error: {ex}");
            pending.Complete(McpToolOutcome.Failure($"{ex.GetType().Name}: {ex.Message}"));
        }
    }

    private sealed class PendingToolCall(string toolName, string argumentsJson) : IDisposable
    {
        private readonly object _sync = new();
        private readonly ManualResetEventSlim _done = new(false);
        private int _completed;
        private bool _disposed;
        private volatile bool _cancelled;

        public string ToolName { get; } = toolName;
        public string ArgumentsJson { get; } = argumentsJson;
        public bool IsCancelled => _cancelled;
        public McpToolOutcome Outcome { get; private set; } = McpToolOutcome.Failure("Request did not complete.");

        public void Complete(McpToolOutcome outcome)
        {
            if (Interlocked.Exchange(ref _completed, 1) != 0)
                return;

            Outcome = outcome;
            lock (_sync)
            {
                if (!_disposed)
                    _done.Set();
            }
        }

        public void Cancel() => _cancelled = true;

        public bool Wait(int millisecondsTimeout) => _done.Wait(millisecondsTimeout);

        public void Dispose()
        {
            lock (_sync)
            {
                if (_disposed)
                    return;

                _disposed = true;
                _done.Dispose();
            }
        }
    }
}
