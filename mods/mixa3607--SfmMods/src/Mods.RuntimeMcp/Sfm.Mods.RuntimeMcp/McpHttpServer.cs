using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text;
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
    private const int MaxHeaderBytes = 32 * 1024;
    private const int MaxBodyBytes = 16 * 1024 * 1024;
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
        _running = false;

        try
        {
            _listener?.Stop();
        }
        catch
        {
            // Ignore listener shutdown errors.
        }

        foreach (var client in _activeClients.Keys)
        {
            try
            {
                client.Close();
            }
            catch
            {
                // Ignore socket close races.
            }
        }

        _activeClients.Clear();

        while (_mainThreadQueue.TryDequeue(out var queued))
            queued.Complete(McpToolOutcome.Failure("Runtime MCP server stopped."));

        _screenshots.CancelAll();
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
            catch (Exception)
            {
                if (!_running)
                    break;
                continue;
            }

            _activeClients[client] = 0;
            ThreadPool.QueueUserWorkItem(_ => HandleClient(client));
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
            if (!TryReadHttpRequest(stream, out var request, out var statusCode, out var errorMessage))
            {
                WriteJsonResponse(stream, statusCode, new JsonObject { ["error"] = errorMessage });
                return;
            }

            if (string.Equals(request.Path, "/health", StringComparison.Ordinal))
            {
                if (!string.Equals(request.Method, "GET", StringComparison.OrdinalIgnoreCase))
                {
                    WritePlainResponse(stream, 405, "Method Not Allowed", string.Empty);
                    return;
                }

                WriteJsonResponse(stream, 200, new JsonObject
                {
                    ["ok"] = true,
                    ["status"] = "running",
                });
                return;
            }

            if (!string.Equals(request.Path, "/mcp", StringComparison.Ordinal))
            {
                WritePlainResponse(stream, 404, "Not Found", string.Empty);
                return;
            }

            if (string.Equals(request.Method, "DELETE", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(request.Method, "OPTIONS", StringComparison.OrdinalIgnoreCase))
            {
                WritePlainResponse(stream, 204, "No Content", string.Empty);
                return;
            }

            if (string.Equals(request.Method, "GET", StringComparison.OrdinalIgnoreCase))
            {
                WritePlainResponse(stream, 405, "Method Not Allowed", string.Empty);
                return;
            }

            if (!string.Equals(request.Method, "POST", StringComparison.OrdinalIgnoreCase))
            {
                WritePlainResponse(stream, 405, "Method Not Allowed", string.Empty);
                return;
            }

            HandleRpcPost(stream, request.Body);
        }
        catch
        {
            // Peer closed or timed out.
        }
        finally
        {
            _activeClients.TryRemove(client, out _);
            try
            {
                client.Close();
            }
            catch
            {
                // Ignore teardown error.
            }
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
            WriteJsonResponse(stream, 400, BuildRpcError(idNode: null, -32700, $"Invalid JSON: {ex.Message}"));
            return;
        }

        using (doc)
        {
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                WriteJsonResponse(stream, 400, BuildRpcError(idNode: null, -32600, "Expected JSON-RPC 2.0 request object."));
                return;
            }

            var hasId = root.TryGetProperty("id", out var idElement);
            var idNode = hasId ? CloneElementToNode(idElement) : null;

            if (!root.TryGetProperty("method", out var methodElement) || methodElement.ValueKind != JsonValueKind.String)
            {
                WriteJsonResponse(stream, 400, BuildRpcError(idNode, -32600, "Missing string 'method' property."));
                return;
            }

            var method = methodElement.GetString()!;
            var hasParams = root.TryGetProperty("params", out var paramsElement) && paramsElement.ValueKind == JsonValueKind.Object;

            if (!hasId || method.StartsWith("notifications/", StringComparison.Ordinal))
            {
                WritePlainResponse(stream, 202, "Accepted", string.Empty);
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

                    WriteJsonResponse(stream, 200, BuildRpcSuccess(idNode, new JsonObject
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
                    WriteJsonResponse(stream, 200, BuildRpcSuccess(idNode, new JsonObject()));
                    return;
                }
                case "tools/list":
                {
                    WriteJsonResponse(stream, 200, BuildRpcSuccess(idNode, new JsonObject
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
                        WriteJsonResponse(stream, 200, BuildRpcError(idNode, -32602, "Missing tool 'name' in tools/call params."));
                        return;
                    }

                    var toolName = nameElem.GetString()!;
                    var argsJson = paramsElement.TryGetProperty("arguments", out var argsElem) && argsElem.ValueKind == JsonValueKind.Object
                        ? argsElem.GetRawText()
                        : "{}";

                    using var pending = new PendingToolCall(toolName, argsJson);
                    _mainThreadQueue.Enqueue(pending);

                    if (!pending.Wait(MainThreadTimeoutMs))
                    {
                        pending.Cancel();
                        WriteJsonResponse(stream, 200, BuildRpcError(
                            idNode,
                            -32000,
                            $"Timed out after {MainThreadTimeoutMs}ms waiting for Unity's main thread."));
                        return;
                    }

                    var outcome = pending.Outcome;
                    WriteJsonResponse(stream, 200, BuildRpcSuccess(idNode, new JsonObject
                    {
                        ["content"] = outcome.Content,
                        ["isError"] = outcome.IsError,
                    }));
                    return;
                }
                default:
                {
                    WriteJsonResponse(stream, 200, BuildRpcError(idNode, -32601, $"Method not found: {method}"));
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
                    var limit = GetInt(args, "limit") ?? 50;
                    var level = GetString(args, "level");
                    var filter = GetString(args, "filter");
                    var sinceId = GetLong(args, "since_id");
                    var clear = GetBool(args, "clear") ?? false;
                    var payload = _logBuffer.Query(limit, level, filter, sinceId, clear);
                    pending.Complete(McpToolOutcome.Success(payload));
                    return;
                }
                case "list_scenes":
                {
                    var includeUnloaded = GetBool(args, "include_unloaded") ?? false;
                    var payload = UnityObjectInspector.ListScenes(_hostObjectProvider(), includeUnloaded);
                    pending.Complete(McpToolOutcome.Success(payload));
                    return;
                }
                case "search_objects":
                {
                    var payload = UnityObjectInspector.SearchObjects(
                        query: GetString(args, "query"),
                        pathFilter: GetString(args, "path"),
                        requestedType: GetString(args, "type"),
                        sceneFilter: GetString(args, "scene"),
                        includeInactive: GetBool(args, "include_inactive") ?? true,
                        exact: GetBool(args, "exact") ?? false,
                        limit: GetInt(args, "limit") ?? 50);
                    pending.Complete(McpToolOutcome.Success(payload));
                    return;
                }
                case "inspect_object":
                {
                    var payload = UnityObjectInspector.InspectObject(
                        instanceId: GetInt(args, "instance_id"),
                        hierarchyPath: GetString(args, "hierarchy_path"),
                        stashKey: GetString(args, "stash_key"),
                        componentSelector: GetString(args, "component"),
                        includeNonPublic: GetBool(args, "include_non_public") ?? false,
                        maxChildren: GetInt(args, "max_children") ?? 50,
                        maxMembers: GetInt(args, "max_members") ?? 100);
                    pending.Complete(McpToolOutcome.Success(payload));
                    return;
                }
                case "capture_screenshot":
                {
                    var outputPath = GetString(args, "output_path");
                    var superSize = GetInt(args, "super_size") ?? 1;
                    var returnImage = GetBool(args, "return_image") ?? true;
                    _screenshots.StartCapture(outputPath, superSize, returnImage, pending.Complete);
                    return;
                }
                case "execute_csharp":
                {
                    var assemblyBase64 = GetString(args, "assembly_base64");
                    var entryType = GetString(args, "entry_type");
                    var entryMethod = GetString(args, "entry_method");
                    if (string.IsNullOrEmpty(assemblyBase64) || string.IsNullOrEmpty(entryType) || string.IsNullOrEmpty(entryMethod))
                    {
                        pending.Complete(McpToolOutcome.Failure(
                            "Missing precompiled Roslyn payload ('assembly_base64', 'entry_type', 'entry_method'). Invoke execute_csharp through mcp-bridge or compile first via 'sfm-tools profile compile-eval'."));
                        return;
                    }

                    var pdbBase64 = GetString(args, "pdb_base64");
                    var sourceFile = GetString(args, "source_file");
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
        catch (Exception ex)
        {
            pending.Complete(McpToolOutcome.Failure($"{ex.GetType().Name}: {ex.Message}"));
        }
    }

    private static bool TryReadHttpRequest(
        NetworkStream stream,
        out ParsedHttpRequest request,
        out int statusCode,
        out string errorMessage)
    {
        request = default;
        statusCode = 400;
        errorMessage = string.Empty;

        var headerBuf = new byte[MaxHeaderBytes];
        var totalRead = 0;
        var headerEnd = -1;

        while (totalRead < MaxHeaderBytes)
        {
            var chunk = stream.Read(headerBuf, totalRead, Math.Min(4096, MaxHeaderBytes - totalRead));
            if (chunk <= 0)
            {
                errorMessage = "Empty HTTP request.";
                return false;
            }

            var searchStart = Math.Max(0, totalRead - 3);
            totalRead += chunk;
            headerEnd = FindHeaderDelimiter(headerBuf, searchStart, totalRead);
            if (headerEnd >= 0)
                break;
        }

        if (headerEnd < 0)
        {
            statusCode = 431;
            errorMessage = "HTTP header block exceeds maximum size.";
            return false;
        }

        var headerText = Encoding.ASCII.GetString(headerBuf, 0, headerEnd);
        var lines = headerText.Split(["\r\n"], StringSplitOptions.None);
        if (lines.Length == 0)
        {
            errorMessage = "Malformed HTTP request line.";
            return false;
        }

        var requestParts = lines[0].Split(' ');
        if (requestParts.Length < 2)
        {
            errorMessage = "Malformed HTTP request line.";
            return false;
        }

        var method = requestParts[0].Trim();
        var rawTarget = requestParts[1].Trim();
        var qIndex = rawTarget.IndexOf('?');
        var path = qIndex >= 0 ? rawTarget[..qIndex] : rawTarget;

        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        for (var i = 1; i < lines.Length; i++)
        {
            var line = lines[i];
            if (line.Length == 0)
                continue;
            var colon = line.IndexOf(':');
            if (colon <= 0)
                continue;
            var name = line[..colon].Trim();
            var val = line[(colon + 1)..].Trim();
            headers[name] = headers.TryGetValue(name, out var existing) ? $"{existing}, {val}" : val;
        }

        if (headers.TryGetValue("Host", out var host) && !IsLoopbackHost(host))
        {
            statusCode = 403;
            errorMessage = "Forbidden Host header (loopback only).";
            return false;
        }

        if (headers.TryGetValue("Origin", out var origin) && !IsAllowedOrigin(origin))
        {
            statusCode = 403;
            errorMessage = "Forbidden Origin header (loopback only).";
            return false;
        }

        var contentLength = 0;
        if (headers.TryGetValue("Content-Length", out var rawLen))
        {
            if (!int.TryParse(rawLen, NumberStyles.Integer, CultureInfo.InvariantCulture, out contentLength) || contentLength < 0)
            {
                errorMessage = "Invalid Content-Length header.";
                return false;
            }

            if (contentLength > MaxBodyBytes)
            {
                statusCode = 413;
                errorMessage = "Request body exceeds maximum size.";
                return false;
            }
        }

        if (headers.TryGetValue("Expect", out var expect) &&
            expect.IndexOf("100-continue", StringComparison.OrdinalIgnoreCase) >= 0)
        {
            var cont = Encoding.ASCII.GetBytes("HTTP/1.1 100 Continue\r\n\r\n");
            stream.Write(cont, 0, cont.Length);
            stream.Flush();
        }

        var bodyStart = headerEnd + 4;
        var alreadyBuffered = totalRead - bodyStart;
        var body = new byte[contentLength];
        if (contentLength > 0)
        {
            var copied = Math.Min(alreadyBuffered, contentLength);
            if (copied > 0)
                Buffer.BlockCopy(headerBuf, bodyStart, body, 0, copied);

            var offset = copied;
            while (offset < contentLength)
            {
                var n = stream.Read(body, offset, contentLength - offset);
                if (n <= 0)
                {
                    errorMessage = "Unexpected EOF while reading HTTP request body.";
                    return false;
                }

                offset += n;
            }
        }

        request = new ParsedHttpRequest(method, path, body);
        return true;
    }

    private static int FindHeaderDelimiter(byte[] buf, int start, int length)
    {
        for (var i = start; i <= length - 4; i++)
        {
            if (buf[i] == '\r' && buf[i + 1] == '\n' && buf[i + 2] == '\r' && buf[i + 3] == '\n')
                return i;
        }

        return -1;
    }

    private static bool IsLoopbackHost(string hostHeader)
    {
        var host = hostHeader.Trim();
        if (host.StartsWith("[", StringComparison.Ordinal))
        {
            var close = host.IndexOf(']');
            if (close > 0)
                host = host[1..close];
        }
        else
        {
            var colon = host.IndexOf(':');
            if (colon >= 0)
                host = host[..colon];
        }

        return host.Equals("127.0.0.1", StringComparison.OrdinalIgnoreCase) ||
               host.Equals("localhost", StringComparison.OrdinalIgnoreCase) ||
               host.Equals("::1", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsAllowedOrigin(string originHeader)
    {
        if (!Uri.TryCreate(originHeader.Trim(), UriKind.Absolute, out var uri))
            return false;

        return uri.Host.Equals("127.0.0.1", StringComparison.OrdinalIgnoreCase) ||
               uri.Host.Equals("localhost", StringComparison.OrdinalIgnoreCase) ||
               uri.Host.Equals("[::1]", StringComparison.OrdinalIgnoreCase) ||
               uri.Host.Equals("::1", StringComparison.OrdinalIgnoreCase);
    }

    private static void WriteJsonResponse(NetworkStream stream, int statusCode, JsonObject payload)
    {
        var reason = statusCode switch
        {
            200 => "OK",
            400 => "Bad Request",
            403 => "Forbidden",
            404 => "Not Found",
            405 => "Method Not Allowed",
            413 => "Payload Too Large",
            431 => "Request Header Fields Too Large",
            _ => "Error",
        };

        var bodyBytes = Encoding.UTF8.GetBytes(payload.ToJsonString());
        var header = $"HTTP/1.1 {statusCode} {reason}\r\n" +
                     "Content-Type: application/json; charset=utf-8\r\n" +
                     $"Content-Length: {bodyBytes.Length}\r\n" +
                     "Connection: close\r\n\r\n";
        var headerBytes = Encoding.ASCII.GetBytes(header);
        stream.Write(headerBytes, 0, headerBytes.Length);
        stream.Write(bodyBytes, 0, bodyBytes.Length);
        stream.Flush();
    }

    private static void WritePlainResponse(NetworkStream stream, int statusCode, string reason, string body)
    {
        var bodyBytes = Encoding.UTF8.GetBytes(body);
        var header = $"HTTP/1.1 {statusCode} {reason}\r\n" +
                     "Content-Type: text/plain; charset=utf-8\r\n" +
                     $"Content-Length: {bodyBytes.Length}\r\n" +
                     "Connection: close\r\n\r\n";
        var headerBytes = Encoding.ASCII.GetBytes(header);
        stream.Write(headerBytes, 0, headerBytes.Length);
        if (bodyBytes.Length > 0)
            stream.Write(bodyBytes, 0, bodyBytes.Length);
        stream.Flush();
    }

    private static JsonObject BuildRpcSuccess(JsonNode? idNode, JsonObject result) =>
        new()
        {
            ["jsonrpc"] = "2.0",
            ["id"] = idNode,
            ["result"] = result,
        };

    private static JsonObject BuildRpcError(JsonNode? idNode, int code, string message) =>
        new()
        {
            ["jsonrpc"] = "2.0",
            ["id"] = idNode,
            ["error"] = new JsonObject
            {
                ["code"] = code,
                ["message"] = message,
            },
        };

    private static JsonNode? CloneElementToNode(JsonElement element) =>
        element.ValueKind switch
        {
            JsonValueKind.String => JsonValue.Create(element.GetString()),
            JsonValueKind.Number when element.TryGetInt64(out var l) => JsonValue.Create(l),
            JsonValueKind.Number => JsonValue.Create(element.GetDouble()),
            _ => null,
        };

    private static string? GetString(JsonElement obj, string name) =>
        obj.TryGetProperty(name, out var prop) && prop.ValueKind == JsonValueKind.String
            ? prop.GetString()
            : null;

    private static int? GetInt(JsonElement obj, string name) =>
        obj.TryGetProperty(name, out var prop) && prop.ValueKind == JsonValueKind.Number && prop.TryGetInt32(out var val)
            ? val
            : null;

    private static long? GetLong(JsonElement obj, string name) =>
        obj.TryGetProperty(name, out var prop) && prop.ValueKind == JsonValueKind.Number && prop.TryGetInt64(out var val)
            ? val
            : null;

    private static bool? GetBool(JsonElement obj, string name) =>
        obj.TryGetProperty(name, out var prop) && prop.ValueKind is JsonValueKind.True or JsonValueKind.False
            ? prop.GetBoolean()
            : null;

    private readonly record struct ParsedHttpRequest(string Method, string Path, byte[] Body);

    private sealed class PendingToolCall(string toolName, string argumentsJson) : IDisposable
    {
        private readonly ManualResetEventSlim _done = new(false);
        private int _completed;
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
            try
            {
                _done.Set();
            }
            catch (ObjectDisposedException)
            {
                // Timed out caller already disposed the wait handle.
            }
        }

        public void Cancel() => _cancelled = true;

        public bool Wait(int millisecondsTimeout) => _done.Wait(millisecondsTimeout);

        public void Dispose() => _done.Dispose();
    }
}
