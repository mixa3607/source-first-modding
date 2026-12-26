using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using BepInEx;
using BepInEx.Logging;

namespace Sfm.Mods.RuntimeControl;

internal sealed class RuntimeDiscoveryFile
{
    private const string FileName = "sfm-runtime-control.json";
    private const int ProtocolVersion = 1;
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    private readonly ManualLogSource _log;

    public RuntimeDiscoveryFile(ManualLogSource log)
    {
        _log = log;
        Token = GenerateToken();
        TokenBytes = Encoding.UTF8.GetBytes(Token);
        FilePath = Path.Combine(Paths.CachePath, FileName);
    }

    public string Token { get; }
    public byte[] TokenBytes { get; }
    public string FilePath { get; }

    public void Write(int port)
    {
        Directory.CreateDirectory(Paths.CachePath);
        var payload = new JsonObject
        {
            ["pid"] = Process.GetCurrentProcess().Id,
            ["port"] = port,
            ["token"] = Token,
            ["startedAtUtc"] = DateTime.UtcNow.ToString("O"),
            ["protocolVersion"] = ProtocolVersion,
        };

        var json = payload.ToJsonString(new JsonSerializerOptions { WriteIndented = true }) + "\n";
        var tempPath = Path.Combine(Paths.CachePath, $".{FileName}.{Guid.NewGuid():N}.tmp");
        File.WriteAllText(tempPath, json, Utf8NoBom);
        try
        {
            if (File.Exists(FilePath))
            {
                File.Replace(tempPath, FilePath, destinationBackupFileName: null);
            }
            else
            {
                File.Move(tempPath, FilePath);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            File.Copy(tempPath, FilePath, overwrite: true);
        }
        finally
        {
            if (File.Exists(tempPath))
            {
                try
                {
                    File.Delete(tempPath);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    _log.LogWarning($"RuntimeControl failed to delete temporary discovery file '{tempPath}': {ex.Message}");
                }
            }
        }
    }

    public void TryDeleteOwn()
    {
        try
        {
            if (!File.Exists(FilePath))
                return;

            using var doc = JsonDocument.Parse(File.ReadAllText(FilePath, Encoding.UTF8));
            if (RuntimeHttpCodec.GetString(doc.RootElement, "token") == Token)
                File.Delete(FilePath);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            // Best-effort cleanup on shutdown.
        }
    }

    private static string GenerateToken()
    {
        var bytes = new byte[32];
        using (var rng = RandomNumberGenerator.Create())
        {
            rng.GetBytes(bytes);
        }

        var chars = new char[bytes.Length * 2];
        const string Hex = "0123456789abcdef";
        for (var i = 0; i < bytes.Length; i++)
        {
            chars[i * 2] = Hex[bytes[i] >> 4];
            chars[i * 2 + 1] = Hex[bytes[i] & 0xF];
        }

        return new string(chars);
    }
}
