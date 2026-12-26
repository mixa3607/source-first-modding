using System.Diagnostics;
using BepInEx;
using BepInEx.Logging;
using UnityEngine;

namespace Sfm.Mods.RuntimeControl;

internal sealed class ScreenshotCaptureManager(ManualLogSource log)
{
    private const double TimeoutSeconds = 5.0;
    private static readonly byte[] PngSignature = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];
    private static readonly byte[] PngIendTrailer = [0x00, 0x00, 0x00, 0x00, 0x49, 0x45, 0x4E, 0x44, 0xAE, 0x42, 0x60, 0x82];

    private readonly ManualLogSource _log = log;
    private readonly object _sync = new();
    private readonly List<PendingCapture> _pending = [];
    private bool _cancelled;

    public void StartCapture(int superSize, Action<RuntimeResponse> complete)
    {
        lock (_sync)
        {
            if (_cancelled)
            {
                complete(RuntimeResponse.Error(503, "RuntimeControl server stopped while starting screenshot capture."));
                return;
            }
        }

        var clampedSuperSize = Math.Min(Math.Max(superSize, 1), 4);
        var cacheDir = Paths.CachePath;
        Directory.CreateDirectory(cacheDir);

        var tempPath = Path.Combine(cacheDir, $".sfm-screenshot-{Guid.NewGuid():N}.png");
        ScreenCapture.CaptureScreenshot(tempPath, clampedSuperSize);
        var capture = new PendingCapture(tempPath, Stopwatch.StartNew(), complete);
        var rejected = false;
        lock (_sync)
        {
            if (_cancelled)
                rejected = true;
            else
                _pending.Add(capture);
        }

        if (rejected)
        {
            TryDeleteFile(tempPath);
            complete(RuntimeResponse.Error(503, "RuntimeControl server stopped while waiting for screenshot capture."));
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
                    _log.LogError($"RuntimeControl screenshot poll error: {ex}");
                    item.Complete(RuntimeResponse.Error(500, $"Failed to read screenshot: {ex.GetType().Name}: {ex.Message}"));
                }

                continue;
            }

            if (ready)
            {
                if (TryRemovePending(item))
                {
                    TryDeleteFile(item.TempPath);
                    item.Complete(RuntimeResponse.Png(pngBytes, width, height));
                }

                continue;
            }

            if (item.Timer.Elapsed.TotalSeconds >= TimeoutSeconds && TryRemovePending(item))
            {
                TryDeleteFile(item.TempPath);
                item.Complete(RuntimeResponse.Error(
                    504,
                    $"Timed out after {TimeoutSeconds:0.#}s waiting for Unity ScreenCapture to write PNG (ensure the game window is not minimized or headless-nographics)."));
            }
        }
    }

    public void CancelAll()
    {
        PendingCapture[] cancelled;
        lock (_sync)
        {
            _cancelled = true;
            if (_pending.Count == 0)
                return;
            cancelled = _pending.ToArray();
            _pending.Clear();
        }

        foreach (var item in cancelled)
        {
            TryDeleteFile(item.TempPath);
            item.Complete(RuntimeResponse.Error(503, "RuntimeControl server stopped while waiting for screenshot capture."));
        }
    }

    private bool TryRemovePending(PendingCapture item)
    {
        lock (_sync)
        {
            return _pending.Remove(item);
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

            if (!MatchesBytes(buffer, 0, PngSignature) ||
                !MatchesBytes(buffer, buffer.Length - PngIendTrailer.Length, PngIendTrailer))
            {
                return false;
            }

            width = ReadInt32BigEndian(buffer, 16);
            height = ReadInt32BigEndian(buffer, 20);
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

    private static bool MatchesBytes(byte[] buffer, int offset, byte[] expected)
    {
        if (offset < 0 || offset + expected.Length > buffer.Length)
            return false;

        for (var i = 0; i < expected.Length; i++)
        {
            if (buffer[offset + i] != expected[i])
                return false;
        }

        return true;
    }

    private static int ReadInt32BigEndian(byte[] buffer, int offset) =>
        (buffer[offset] << 24) |
        (buffer[offset + 1] << 16) |
        (buffer[offset + 2] << 8) |
        buffer[offset + 3];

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
            _log.LogWarning($"RuntimeControl failed to delete temporary screenshot '{path}': {ex}");
        }
    }

    private sealed record PendingCapture(
        string TempPath,
        Stopwatch Timer,
        Action<RuntimeResponse> Complete);
}
