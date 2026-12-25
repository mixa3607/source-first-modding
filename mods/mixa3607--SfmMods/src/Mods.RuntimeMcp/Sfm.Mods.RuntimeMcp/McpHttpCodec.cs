using System.Globalization;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Sfm.Mods.RuntimeMcp;

internal readonly record struct ParsedHttpRequest(string Method, string Path, byte[] Body);

internal static class McpHttpCodec
{
    private const int MaxHeaderBytes = 32 * 1024;
    private const int MaxBodyBytes = 16 * 1024 * 1024;

    public static bool TryReadHttpRequest(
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

    public static void WriteJsonResponse(NetworkStream stream, int statusCode, JsonObject payload)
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

    public static void WritePlainResponse(NetworkStream stream, int statusCode, string reason, string body)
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

    public static JsonObject BuildRpcSuccess(JsonNode? idNode, JsonObject result) =>
        new()
        {
            ["jsonrpc"] = "2.0",
            ["id"] = idNode,
            ["result"] = result,
        };

    public static JsonObject BuildRpcError(JsonNode? idNode, int code, string message) =>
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

    public static JsonNode? CloneElementToNode(JsonElement element) =>
        element.ValueKind switch
        {
            JsonValueKind.String => JsonValue.Create(element.GetString()),
            JsonValueKind.Number when element.TryGetInt64(out var l) => JsonValue.Create(l),
            JsonValueKind.Number => JsonValue.Create(element.GetDouble()),
            _ => null,
        };

    public static string? GetString(JsonElement obj, string name) =>
        obj.TryGetProperty(name, out var prop) && prop.ValueKind == JsonValueKind.String
            ? prop.GetString()
            : null;

    public static int? GetInt(JsonElement obj, string name) =>
        obj.TryGetProperty(name, out var prop) && prop.ValueKind == JsonValueKind.Number && prop.TryGetInt32(out var val)
            ? val
            : null;

    public static long? GetLong(JsonElement obj, string name) =>
        obj.TryGetProperty(name, out var prop) && prop.ValueKind == JsonValueKind.Number && prop.TryGetInt64(out var val)
            ? val
            : null;

    public static bool? GetBool(JsonElement obj, string name) =>
        obj.TryGetProperty(name, out var prop) && prop.ValueKind is JsonValueKind.True or JsonValueKind.False
            ? prop.GetBoolean()
            : null;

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
}
