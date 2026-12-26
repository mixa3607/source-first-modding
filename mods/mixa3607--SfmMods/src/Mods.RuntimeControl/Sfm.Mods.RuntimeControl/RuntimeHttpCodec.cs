using System.Globalization;
using System.Net.Sockets;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Sfm.Mods.RuntimeControl;

internal readonly record struct ParsedHttpRequest(
    string Method,
    string Path,
    IReadOnlyDictionary<string, string> Query,
    byte[] Body);

internal sealed class RuntimeResponse
{
    public int StatusCode { get; }
    public string ContentType { get; }
    public byte[] Body { get; }
    public IReadOnlyDictionary<string, string>? ExtraHeaders { get; }

    private RuntimeResponse(
        int statusCode,
        string contentType,
        byte[] body,
        IReadOnlyDictionary<string, string>? extraHeaders = null)
    {
        StatusCode = statusCode;
        ContentType = contentType;
        Body = body;
        ExtraHeaders = extraHeaders;
    }

    public static RuntimeResponse Json(int statusCode, JsonNode payload) =>
        new(statusCode, "application/json; charset=utf-8", Encoding.UTF8.GetBytes(payload.ToJsonString()));

    public static RuntimeResponse Error(int statusCode, string message) =>
        Json(statusCode, new JsonObject { ["error"] = message });

    public static RuntimeResponse Png(byte[] pngBytes, int width, int height) =>
        new(
            200,
            "image/png",
            pngBytes,
            new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["X-Image-Width"] = width.ToString(CultureInfo.InvariantCulture),
                ["X-Image-Height"] = height.ToString(CultureInfo.InvariantCulture),
            });
}

internal static class RuntimeHttpCodec
{
    internal const string TokenHeaderName = "X-Sfm-Token";
    private const int MaxHeaderBytes = 32 * 1024;
    private const int MaxBodyBytes = 16 * 1024 * 1024;

    public static bool TryReadHttpRequest(
        NetworkStream stream,
        byte[] expectedTokenBytes,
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
        if (!TryParseQuery(qIndex >= 0 ? rawTarget[(qIndex + 1)..] : string.Empty, out var query))
        {
            errorMessage = "Malformed query string.";
            return false;
        }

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

        if (!headers.TryGetValue("Host", out var host) || !IsLoopbackHost(host))
        {
            statusCode = 403;
            errorMessage = "Missing or forbidden Host header (loopback only).";
            return false;
        }

        if (headers.ContainsKey("Origin"))
        {
            statusCode = 403;
            errorMessage = "Browser Origin header is not allowed.";
            return false;
        }

        if (!headers.TryGetValue(TokenHeaderName, out var token) ||
            !TokenMatches(token, expectedTokenBytes))
        {
            statusCode = 401;
            errorMessage = "Missing or invalid X-Sfm-Token header.";
            return false;
        }

        if (headers.ContainsKey("Transfer-Encoding"))
        {
            errorMessage = "Transfer-Encoding is not supported; send Content-Length.";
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

        request = new ParsedHttpRequest(method, path, query, body);
        return true;
    }

    public static void WriteResponse(NetworkStream stream, RuntimeResponse response)
    {
        var reason = response.StatusCode switch
        {
            200 => "OK",
            400 => "Bad Request",
            401 => "Unauthorized",
            403 => "Forbidden",
            404 => "Not Found",
            405 => "Method Not Allowed",
            413 => "Payload Too Large",
            431 => "Request Header Fields Too Large",
            500 => "Internal Server Error",
            503 => "Service Unavailable",
            504 => "Gateway Timeout",
            _ => "Error",
        };

        var sb = new StringBuilder(256);
        sb.Append("HTTP/1.1 ").Append(response.StatusCode.ToString(CultureInfo.InvariantCulture)).Append(' ').Append(reason).Append("\r\n");
        sb.Append("Content-Type: ").Append(response.ContentType).Append("\r\n");
        sb.Append("Content-Length: ").Append(response.Body.Length.ToString(CultureInfo.InvariantCulture)).Append("\r\n");
        if (response.ExtraHeaders is not null)
        {
            foreach (var kv in response.ExtraHeaders)
                sb.Append(kv.Key).Append(": ").Append(kv.Value).Append("\r\n");
        }

        sb.Append("Connection: close\r\n\r\n");
        var headerBytes = Encoding.ASCII.GetBytes(sb.ToString());
        stream.Write(headerBytes, 0, headerBytes.Length);
        if (response.Body.Length > 0)
            stream.Write(response.Body, 0, response.Body.Length);
        stream.Flush();
    }

    public static string? GetString(JsonElement obj, string name) =>
        obj.ValueKind == JsonValueKind.Object &&
        obj.TryGetProperty(name, out var prop) &&
        prop.ValueKind == JsonValueKind.String
            ? prop.GetString()
            : null;

    public static int? GetInt(JsonElement obj, string name) =>
        obj.ValueKind == JsonValueKind.Object &&
        obj.TryGetProperty(name, out var prop) &&
        prop.ValueKind == JsonValueKind.Number &&
        prop.TryGetInt32(out var val)
            ? val
            : null;

    public static int? GetQueryInt(IReadOnlyDictionary<string, string> query, string name) =>
        query.TryGetValue(name, out var raw) && int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var val)
            ? val
            : null;

    public static long? GetQueryLong(IReadOnlyDictionary<string, string> query, string name) =>
        query.TryGetValue(name, out var raw) && long.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var val)
            ? val
            : null;

    public static bool GetQueryBool(IReadOnlyDictionary<string, string> query, string name) =>
        query.TryGetValue(name, out var raw) &&
        (string.Equals(raw, "true", StringComparison.OrdinalIgnoreCase) || string.Equals(raw, "1", StringComparison.Ordinal));

    private static bool TryParseQuery(string queryString, out Dictionary<string, string> result)
    {
        result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (string.IsNullOrEmpty(queryString))
            return true;

        try
        {
            foreach (var part in queryString.Split(['&'], StringSplitOptions.RemoveEmptyEntries))
            {
                var eq = part.IndexOf('=');
                if (eq < 0)
                {
                    result[Uri.UnescapeDataString(part)] = string.Empty;
                }
                else
                {
                    var key = Uri.UnescapeDataString(part[..eq]);
                    var val = Uri.UnescapeDataString(part[(eq + 1)..].Replace('+', ' '));
                    result[key] = val;
                }
            }

            return true;
        }
        catch (UriFormatException)
        {
            result.Clear();
            return false;
        }
    }

    private static bool TokenMatches(string candidate, byte[] expectedBytes)
    {
        var candidateBytes = Encoding.UTF8.GetBytes(candidate.Trim());
        return FixedTimeEquals(candidateBytes, expectedBytes);
    }

    [MethodImpl(MethodImplOptions.NoInlining | MethodImplOptions.NoOptimization)]
    private static bool FixedTimeEquals(byte[] left, byte[] right)
    {
        if (left.Length != right.Length)
            return false;

        var diff = 0;
        for (var i = 0; i < left.Length; i++)
            diff |= left[i] ^ right[i];
        return diff == 0;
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
        var trimmed = hostHeader.Trim();
        if (string.IsNullOrEmpty(trimmed) ||
            trimmed.IndexOf(',') >= 0 ||
            trimmed.IndexOf('/') >= 0 ||
            trimmed.IndexOf('@') >= 0 ||
            !Uri.TryCreate($"http://{trimmed}", UriKind.Absolute, out var uri))
        {
            return false;
        }

        return uri.AbsolutePath == "/" &&
               string.IsNullOrEmpty(uri.Query) &&
               string.IsNullOrEmpty(uri.Fragment) &&
               (uri.Host.Equals("127.0.0.1", StringComparison.OrdinalIgnoreCase) ||
                uri.Host.Equals("localhost", StringComparison.OrdinalIgnoreCase) ||
                uri.Host.Equals("[::1]", StringComparison.OrdinalIgnoreCase) ||
                uri.Host.Equals("::1", StringComparison.OrdinalIgnoreCase));
    }
}
