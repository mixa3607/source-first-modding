using System.Buffers.Binary;
using System.Diagnostics;
using System.Text.Json.Nodes;
using BepInEx;
using UnityEngine;

namespace Sfm.Mods.RuntimeMcp;

internal sealed class ScreenshotCaptureManager
{
    private const double TimeoutSeconds = 5.0;
    private static readonly byte[] PngSignature = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];
    private static readonly byte[] PngIendTrailer = [0x00, 0x00, 0x00, 0x00, 0x49, 0x45, 0x4E, 0x44, 0xAE, 0x42, 0x60, 0x82];

    private readonly List<PendingCapture> _pending = [];

    public void StartCapture(
        string? requestedPath,
        int superSize,
        bool returnImage,
        Action<McpToolOutcome> complete)
    {
        var clampedSuperSize = Math.Clamp(superSize, 1, 4);
        var screenshotsDir = Path.Combine(Paths.BepInExRootPath, "screenshots");
        Directory.CreateDirectory(screenshotsDir);

        string finalPath;
        if (string.IsNullOrWhiteSpace(requestedPath))
        {
            finalPath = Path.Combine(screenshotsDir, $"screenshot-{DateTime.UtcNow:yyyyMMdd-HHmmss-fff}.png");
        }
        else if (Path.IsPathRooted(requestedPath))
        {
            finalPath = Path.GetFullPath(requestedPath);
            var parent = Path.GetDirectoryName(finalPath);
            if (!string.IsNullOrEmpty(parent))
                Directory.CreateDirectory(parent);
        }
        else
        {
            finalPath = Path.GetFullPath(Path.Combine(screenshotsDir, requestedPath));
            var parent = Path.GetDirectoryName(finalPath);
            if (!string.IsNullOrEmpty(parent))
                Directory.CreateDirectory(parent);
        }

        var tempPath = Path.Combine(screenshotsDir, $".tmp-{Guid.NewGuid():N}.png");
        ScreenCapture.CaptureScreenshot(tempPath, clampedSuperSize);
        _pending.Add(new PendingCapture(tempPath, finalPath, returnImage, Stopwatch.StartNew(), complete));
    }

    public void Tick()
    {
        for (var i = _pending.Count - 1; i >= 0; i--)
        {
            var item = _pending[i];
            if (TryReadCompletedPng(item.TempPath, out var pngBytes, out var width, out var height))
            {
                _pending.RemoveAt(i);
                CompleteCapture(item, pngBytes, width, height);
                continue;
            }

            if (item.Timer.Elapsed.TotalSeconds >= TimeoutSeconds)
            {
                _pending.RemoveAt(i);
                TryDeleteFile(item.TempPath);
                item.Complete(McpToolOutcome.Failure(
                    $"Timed out after {TimeoutSeconds:0.#}s waiting for Unity ScreenCapture to write PNG (ensure the game window is not minimized or headless-nographics)."));
            }
        }
    }

    public void CancelAll()
    {
        foreach (var item in _pending)
        {
            TryDeleteFile(item.TempPath);
            item.Complete(McpToolOutcome.Failure("Runtime MCP server stopped while waiting for screenshot capture."));
        }

        _pending.Clear();
    }

    private static void CompleteCapture(PendingCapture item, byte[] pngBytes, int width, int height)
    {
        try
        {
            File.Copy(item.TempPath, item.FinalPath, overwrite: true);
            TryDeleteFile(item.TempPath);

            var metadata = new JsonObject
            {
                ["path"] = item.FinalPath,
                ["width"] = width,
                ["height"] = height,
                ["byteLength"] = pngBytes.Length,
            };

            var content = new JsonArray
            {
                new JsonObject
                {
                    ["type"] = "text",
                    ["text"] = metadata.ToJsonString(),
                },
            };

            if (item.ReturnImage)
            {
                content.Add(new JsonObject
                {
                    ["type"] = "image",
                    ["data"] = Convert.ToBase64String(pngBytes),
                    ["mimeType"] = "image/png",
                });
            }

            item.Complete(McpToolOutcome.Success(metadata, content));
        }
        catch (Exception ex)
        {
            TryDeleteFile(item.TempPath);
            item.Complete(McpToolOutcome.Failure($"Failed to finalize screenshot '{item.FinalPath}': {ex.Message}"));
        }
    }

    private static bool TryReadCompletedPng(string path, out byte[] bytes, out int width, out int height)
    {
        bytes = [];
        width = 0;
        height = 0;

        if (!File.Exists(path))
            return false;

        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.None);
            if (stream.Length < 36)
                return false;

            var buffer = new byte[stream.Length];
            var offset = 0;
            while (offset < buffer.Length)
            {
                var read = stream.Read(buffer, offset, buffer.Length - offset);
                if (read == 0)
                    break;
                offset += read;
            }

            if (offset != buffer.Length)
                return false;

            if (!buffer.AsSpan(0, PngSignature.Length).SequenceEqual(PngSignature) ||
                !buffer.AsSpan(buffer.Length - PngIendTrailer.Length, PngIendTrailer.Length).SequenceEqual(PngIendTrailer))
            {
                return false;
            }

            width = BinaryPrimitives.ReadInt32BigEndian(buffer.AsSpan(16, 4));
            height = BinaryPrimitives.ReadInt32BigEndian(buffer.AsSpan(20, 4));
            bytes = buffer;
            return true;
        }
        catch (IOException)
        {
            return false;
        }
        catch (UnauthorizedAccessException)
        {
            return false;
        }
    }

    private static void TryDeleteFile(string path)
    {
        try
        {
            if (File.Exists(path))
                File.Delete(path);
        }
        catch
        {
            // Best-effort temp cleanup.
        }
    }

    private sealed record PendingCapture(
        string TempPath,
        string FinalPath,
        bool ReturnImage,
        Stopwatch Timer,
        Action<McpToolOutcome> Complete);
}
