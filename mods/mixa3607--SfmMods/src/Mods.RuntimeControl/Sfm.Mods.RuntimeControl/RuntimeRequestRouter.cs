using System.Text.Json;
using BepInEx.Logging;
using UnityEngine;

namespace Sfm.Mods.RuntimeControl;

internal sealed class RuntimeRequestRouter(
    ManualLogSource log,
    RuntimeLogBuffer logBuffer,
    ScreenshotCaptureManager screenshots,
    Func<GameObject> hostObjectProvider)
{
    private readonly ManualLogSource _log = log;
    private readonly RuntimeLogBuffer _logBuffer = logBuffer;
    private readonly ScreenshotCaptureManager _screenshots = screenshots;
    private readonly Func<GameObject> _hostObjectProvider = hostObjectProvider;

    public static bool IsSupportedRoute(string method, string path, out bool methodNotAllowed, out bool requiresMainThread)
    {
        methodNotAllowed = false;
        requiresMainThread = true;
        switch (path)
        {
            case "/logs":
                requiresMainThread = false;
                if (string.Equals(method, "GET", StringComparison.OrdinalIgnoreCase))
                    return true;
                methodNotAllowed = true;
                return false;
            case "/status":
                if (string.Equals(method, "GET", StringComparison.OrdinalIgnoreCase))
                    return true;
                methodNotAllowed = true;
                return false;
            case "/screenshot":
            case "/eval":
                if (string.Equals(method, "POST", StringComparison.OrdinalIgnoreCase))
                    return true;
                methodNotAllowed = true;
                return false;
            default:
                return false;
        }
    }

    public RuntimeResponse ExecuteOffThread(ParsedHttpRequest request)
    {
        if (request.Path == "/logs")
        {
            var limit = RuntimeHttpCodec.GetQueryInt(request.Query, "limit") ?? 50;
            var level = request.Query.TryGetValue("level", out var lvl) ? lvl : null;
            var sinceId = RuntimeHttpCodec.GetQueryLong(request.Query, "since_id");
            return RuntimeResponse.Json(200, _logBuffer.Query(limit, level, sinceId));
        }

        return RuntimeResponse.Error(404, $"Unknown endpoint: {request.Path}");
    }

    public void ExecuteOnMainThread(ParsedHttpRequest request, Action<RuntimeResponse> complete)
    {
        try
        {
            switch (request.Path)
            {
                case "/status":
                {
                    var includeUnloaded = RuntimeHttpCodec.GetQueryBool(request.Query, "include_unloaded");
                    var payload = RuntimeStatusBuilder.BuildStatus(_hostObjectProvider(), _logBuffer, includeUnloaded);
                    complete(RuntimeResponse.Json(200, payload));
                    return;
                }
                case "/screenshot":
                {
                    var superSize = 1;
                    if (request.Body.Length > 0)
                    {
                        if (!TryParseJsonObjectBody(request.Body, out var doc, out var parseError))
                        {
                            complete(parseError!);
                            return;
                        }

                        using (doc)
                        {
                            superSize = RuntimeHttpCodec.GetInt(doc!.RootElement, "superSize") ?? 1;
                        }
                    }

                    _screenshots.StartCapture(superSize, complete);
                    return;
                }
                case "/eval":
                {
                    if (request.Body.Length == 0)
                    {
                        complete(RuntimeResponse.Error(400, "Missing JSON request body."));
                        return;
                    }

                    if (!TryParseJsonObjectBody(request.Body, out var doc, out var parseError))
                    {
                        complete(parseError!);
                        return;
                    }

                    using (doc)
                    {
                        var root = doc!.RootElement;
                        var assemblyBase64 = RuntimeHttpCodec.GetString(root, "assemblyBase64");
                        var entryType = RuntimeHttpCodec.GetString(root, "entryType");
                        var entryMethod = RuntimeHttpCodec.GetString(root, "entryMethod");
                        if (string.IsNullOrEmpty(assemblyBase64) || string.IsNullOrEmpty(entryType) || string.IsNullOrEmpty(entryMethod))
                        {
                            complete(RuntimeResponse.Error(
                                400,
                                "Missing precompiled Roslyn payload ('assemblyBase64', 'entryType', 'entryMethod')."));
                            return;
                        }

                        var pdbBase64 = RuntimeHttpCodec.GetString(root, "pdbBase64");
                        var sourceFile = RuntimeHttpCodec.GetString(root, "sourceFile");
                        var payload = RuntimeEvalExecutor.ExecutePrecompiled(
                            assemblyBase64,
                            pdbBase64,
                            entryType,
                            entryMethod,
                            sourceFile,
                            _logBuffer);
                        complete(RuntimeResponse.Json(200, payload));
                        return;
                    }
                }
                default:
                {
                    complete(RuntimeResponse.Error(404, $"Unknown endpoint: {request.Path}"));
                    return;
                }
            }
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException)
        {
            _log.LogWarning($"RuntimeControl '{request.Path}' failed: {ex.GetType().Name}: {ex.Message}");
            complete(RuntimeResponse.Error(500, $"{ex.GetType().Name}: {ex.Message}"));
        }
        catch (Exception ex)
        {
            _log.LogError($"RuntimeControl '{request.Path}' encountered an unexpected error: {ex}");
            complete(RuntimeResponse.Error(500, $"{ex.GetType().Name}: {ex.Message}"));
        }
    }

    private static bool TryParseJsonObjectBody(byte[] body, out JsonDocument? document, out RuntimeResponse? errorResponse)
    {
        try
        {
            document = JsonDocument.Parse(body);
        }
        catch (JsonException ex)
        {
            document = null;
            errorResponse = RuntimeResponse.Error(400, $"Invalid JSON body: {ex.Message}");
            return false;
        }

        if (document.RootElement.ValueKind != JsonValueKind.Object)
        {
            document.Dispose();
            document = null;
            errorResponse = RuntimeResponse.Error(400, "Request body must be a JSON object.");
            return false;
        }

        errorResponse = null;
        return true;
    }
}
