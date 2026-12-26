using System.Globalization;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging;

namespace Sfm.Tools.Services.GameProfiles;

internal sealed record RuntimeControlEndpoint(int Pid, int Port, string Token);

internal sealed record RuntimeScreenshotResult(byte[] PngBytes, int Width, int Height);

internal sealed class RuntimeControlClient(ILogger<RuntimeControlClient> logger) : IDisposable
{
    private const int SupportedProtocolVersion = 1;
    private const string TokenHeaderName = "X-Sfm-Token";

    private readonly ILogger<RuntimeControlClient> _logger = logger;
    private readonly HttpClient _httpClient = new(new SocketsHttpHandler { UseProxy = false })
    {
        Timeout = TimeSpan.FromSeconds(45),
    };

    public static string GetDiscoveryPath(string runDir) =>
        Path.Combine(runDir, "BepInEx", "cache", "sfm-runtime-control.json");

    public static RuntimeControlEndpoint? TryReadEndpoint(string runDir)
    {
        var path = GetDiscoveryPath(runDir);
        if (!File.Exists(path))
            return null;

        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(path, Encoding.UTF8));
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                return null;

            if (root.TryGetProperty("protocolVersion", out var pvProp) &&
                (!pvProp.TryGetInt32(out var protocolVersion) || protocolVersion != SupportedProtocolVersion))
            {
                return null;
            }

            if (!root.TryGetProperty("port", out var portProp) || !portProp.TryGetInt32(out var port) || port is <= 0 or > 65535)
                return null;

            if (!root.TryGetProperty("token", out var tokenProp) || tokenProp.ValueKind != JsonValueKind.String)
                return null;

            var token = tokenProp.GetString();
            if (string.IsNullOrEmpty(token) || !IsValidHeaderToken(token))
                return null;

            var pid = root.TryGetProperty("pid", out var pidProp) && pidProp.TryGetInt32(out var parsedPid) ? parsedPid : 0;
            return new RuntimeControlEndpoint(pid, port, token);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return null;
        }
    }

    public void DeleteStaleEndpoint(string runDir)
    {
        var path = GetDiscoveryPath(runDir);
        try
        {
            if (File.Exists(path))
                File.Delete(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogDebug(ex, "Could not delete stale RuntimeControl endpoint file '{Path}'", path);
        }
    }

    public async Task<JsonNode?> TryGetStatusAsync(
        string runDir,
        bool includeUnloadedScenes,
        int? expectedPid,
        CancellationToken ct)
    {
        var endpoint = TryReadEndpoint(runDir);
        if (endpoint is null)
            return null;

        if (expectedPid is > 0 && endpoint.Pid > 0 && endpoint.Pid != expectedPid.Value)
        {
            _logger.LogDebug(
                "Ignoring stale RuntimeControl endpoint file (endpoint PID {EndpointPid} != live PID {LivePid})",
                endpoint.Pid,
                expectedPid.Value);
            return null;
        }

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(TimeSpan.FromSeconds(5));
        try
        {
            var query = includeUnloadedScenes ? "?include_unloaded=true" : string.Empty;
            return await SendJsonRequestAsync(endpoint, HttpMethod.Get, $"/status{query}", body: null, timeoutCts.Token);
        }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or InvalidOperationException or FormatException or JsonException && !ct.IsCancellationRequested)
        {
            _logger.LogDebug(ex, "RuntimeControl /status unavailable on port {Port}", endpoint.Port);
            return null;
        }
    }

    public Task<JsonNode> GetLogsAsync(
        string runDir,
        int limit,
        string? level,
        long? sinceId,
        CancellationToken ct)
    {
        var endpoint = ReadRequiredEndpoint(runDir);
        var parts = new List<string> { $"limit={Math.Clamp(limit, 1, 1000)}" };
        if (!string.IsNullOrWhiteSpace(level))
            parts.Add($"level={Uri.EscapeDataString(level.Trim())}");
        if (sinceId.HasValue)
            parts.Add($"since_id={sinceId.Value.ToString(CultureInfo.InvariantCulture)}");

        return SendJsonRequestAsync(endpoint, HttpMethod.Get, $"/logs?{string.Join('&', parts)}", body: null, ct);
    }

    public async Task<RuntimeScreenshotResult> CaptureScreenshotAsync(
        string runDir,
        int superSize,
        CancellationToken ct)
    {
        var endpoint = ReadRequiredEndpoint(runDir);
        var payload = new JsonObject { ["superSize"] = Math.Clamp(superSize, 1, 4) };
        using var request = CreateRequest(endpoint, HttpMethod.Post, "/screenshot", payload);
        using var response = await SendCoreAsync(endpoint, request, ct);

        if (!response.IsSuccessStatusCode)
            throw await BuildHttpErrorAsync(response, "/screenshot", ct);

        var bytes = await response.Content.ReadAsByteArrayAsync(ct);
        var width = TryParseIntHeader(response.Headers, "X-Image-Width");
        var height = TryParseIntHeader(response.Headers, "X-Image-Height");
        return new RuntimeScreenshotResult(bytes, width, height);
    }

    public Task<JsonNode> ExecuteEvalAsync(
        string runDir,
        RuntimeEvalCompileResult compiled,
        string? sourceFile,
        CancellationToken ct)
    {
        var endpoint = ReadRequiredEndpoint(runDir);
        var payload = new JsonObject
        {
            ["assemblyBase64"] = compiled.AssemblyBase64,
            ["pdbBase64"] = compiled.PdbBase64,
            ["entryType"] = compiled.EntryType,
            ["entryMethod"] = compiled.EntryMethod,
        };
        if (!string.IsNullOrEmpty(sourceFile))
            payload["sourceFile"] = sourceFile;

        return SendJsonRequestAsync(endpoint, HttpMethod.Post, "/eval", payload, ct);
    }

    public void Dispose() => _httpClient.Dispose();

    private static RuntimeControlEndpoint ReadRequiredEndpoint(string runDir)
    {
        var path = GetDiscoveryPath(runDir);
        var endpoint = TryReadEndpoint(runDir);
        if (endpoint is null)
        {
            throw new InvalidOperationException(
                $"RuntimeControl endpoint file not found or invalid at '{path}'. Start the profile with Sfm.Mods.RuntimeControl enabled and wait for BepInEx initialization.");
        }

        return endpoint;
    }

    private async Task<JsonNode> SendJsonRequestAsync(
        RuntimeControlEndpoint endpoint,
        HttpMethod method,
        string pathAndQuery,
        JsonNode? body,
        CancellationToken ct)
    {
        using var request = CreateRequest(endpoint, method, pathAndQuery, body);
        using var response = await SendCoreAsync(endpoint, request, ct);

        if (!response.IsSuccessStatusCode)
            throw await BuildHttpErrorAsync(response, pathAndQuery, ct);

        var responseText = await response.Content.ReadAsStringAsync(ct);
        return JsonNode.Parse(responseText)
               ?? throw new InvalidOperationException($"RuntimeControl '{pathAndQuery}' returned an empty JSON response.");
    }

    private async Task<HttpResponseMessage> SendCoreAsync(
        RuntimeControlEndpoint endpoint,
        HttpRequestMessage request,
        CancellationToken ct)
    {
        try
        {
            return await _httpClient.SendAsync(request, HttpCompletionOption.ResponseContentRead, ct);
        }
        catch (HttpRequestException ex)
        {
            throw new InvalidOperationException(
                $"Could not connect to RuntimeControl server on 127.0.0.1:{endpoint.Port} (PID {endpoint.Pid}): {ex.Message}",
                ex);
        }
    }

    private static HttpRequestMessage CreateRequest(
        RuntimeControlEndpoint endpoint,
        HttpMethod method,
        string pathAndQuery,
        JsonNode? body)
    {
        var request = new HttpRequestMessage(method, $"http://127.0.0.1:{endpoint.Port}{pathAndQuery}");
        request.Headers.Add(TokenHeaderName, endpoint.Token);
        if (body is not null)
        {
            request.Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json");
        }

        return request;
    }

    private static async Task<InvalidOperationException> BuildHttpErrorAsync(
        HttpResponseMessage response,
        string pathAndQuery,
        CancellationToken ct)
    {
        var text = await response.Content.ReadAsStringAsync(ct);
        string? serverError = null;
        if (!string.IsNullOrWhiteSpace(text))
        {
            try
            {
                using var doc = JsonDocument.Parse(text);
                if (doc.RootElement.ValueKind == JsonValueKind.Object &&
                    doc.RootElement.TryGetProperty("error", out var errProp) &&
                    errProp.ValueKind == JsonValueKind.String)
                {
                    serverError = errProp.GetString();
                }
            }
            catch (JsonException)
            {
                // Fall back to raw response body below.
            }
        }

        var detail = serverError ?? (string.IsNullOrWhiteSpace(text) ? response.ReasonPhrase : text.Trim());
        return new InvalidOperationException(
            $"RuntimeControl '{pathAndQuery}' failed (HTTP {(int)response.StatusCode}): {detail}");
    }

    private static bool IsValidHeaderToken(string token)
    {
        foreach (var ch in token)
        {
            if (ch is < '!' or > '~')
                return false;
        }

        return true;
    }

    private static int TryParseIntHeader(HttpResponseHeaders headers, string name) =>
        headers.TryGetValues(name, out var values) &&
        int.TryParse(values.FirstOrDefault(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed)
            ? parsed
            : 0;
}
