using System.Buffers.Binary;
using System.Diagnostics;
using System.Text.Json.Nodes;
using BepInEx;
using BepInEx.Logging;
using UnityEngine;

namespace Sfm.Mods.RuntimeMcp;

internal sealed class ScreenshotCaptureManager(ManualLogSource log)
{
    private const double TimeoutSeconds = 5.0;
    private static readonly byte[] PngSignature = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];
    private static readonly byte[] PngIendTrailer = [0x00, 0x00, 0x00, 0x00, 0x49, 0x45, 0x4E, 0x44, 0xAE, 0x42, 0x60, 0x82];

    private readonly ManualLogSource _log = log;
    private readonly object _sync = new();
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
        var capture = new PendingCapture(tempPath, finalPath, returnImage, Stopwatch.StartNew(), complete);
        lock (_sync)
        {
            _pending.Add(capture);
        }
    }

    public void Tick()
    {
        PendingCapture[] snapshot;
        lock (_sync)
        {
            if (_pending.Count == 0)
                return;
            snapshot = _pending.ToArray();
        }

        for (var i = snapshot.Length - 1; i >= 0; i--)
        {
            var item = snapshot[i];
            bool ready;
            byte[] pngBytes;
            int width;
            int height;
            try
            {
                ready = TryReadCompletedPng(item.TempPath, out pngBytes, out width, out height);
            }
            catch (Exception ex)
            {
                if (TryRemovePending(item))
                {
                    TryDeleteFile(item.TempPath);
                    _log.LogError($"Runtime MCP screenshot poll error for '{item.FinalPath}': {ex}");
                    item.Complete(McpToolOutcome.Failure($"Failed to read screenshot '{item.FinalPath}': {ex.GetType().Name}: {ex.Message}"));
                }

                continue;
            }

            if (ready)
            {
                if (TryRemovePending(item))
                    CompleteCapture(item, pngBytes, width, height);
                continue;
            }

            if (item.Timer.Elapsed.TotalSeconds >= TimeoutSeconds && TryRemovePending(item))
            {
                TryDeleteFile(item.TempPath);
                item.Complete(McpToolOutcome.Failure(
                    $"Timed out after {TimeoutSeconds:0.#}s waiting for Unity ScreenCapture to write PNG (ensure the game window is not minimized or headless-nographics)."));
            }
        }
    }

    public void CancelAll()
    {
        PendingCapture[] cancelled;
        lock (_sync)
        {
            if (_pending.Count == 0)
                return;
            cancelled = _pending.ToArray();
            _pending.Clear();
        }

        foreach (var item in cancelled)
        {
            TryDeleteFile(item.TempPath);
            item.Complete(McpToolOutcome.Failure("Runtime MCP server stopped while waiting for screenshot capture."));
        }
    }

    private bool TryRemovePending(PendingCapture item)
    {
        lock (_sync)
        {
            return _pending.Remove(item);
        }
    }

    private void CompleteCapture(PendingCapture item, byte[] pngBytes, int width, int height)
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
            _log.LogError($"Runtime MCP screenshot finalization failed for '{item.FinalPath}': {ex}");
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

    private void TryDeleteFile(string path)
    {
        try
        {
            if (File.Exists(path))
                File.Delete(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Best-effort temp cleanup when Unity still holds a handle.
        }
        catch (Exception ex)
        {
            _log.LogWarning($"Runtime MCP failed to delete temporary screenshot '{path}': {ex}");
        }
    }

    private sealed record PendingCapture(
        string TempPath,
        string FinalPath,
        bool ReturnImage,
        Stopwatch Timer,
        Action<McpToolOutcome> Complete);
}
