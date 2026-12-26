using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using BepInEx.Logging;
using UnityEngine;

namespace Sfm.Mods.RuntimeControl;

internal sealed class RuntimeHttpServer : IDisposable
{
    private const int MainThreadTimeoutMs = 30_000;

    private readonly int _requestedPort;
    private readonly ManualLogSource _log;
    private readonly ScreenshotCaptureManager _screenshots;
    private readonly RuntimeDiscoveryFile _discovery;
    private readonly RuntimeRequestRouter _router;
    private readonly ConcurrentQueue<PendingRequest> _mainThreadQueue = new();
    private readonly ConcurrentDictionary<TcpClient, byte> _activeClients = new();

    private TcpListener? _listener;
    private Thread? _acceptThread;
    private volatile bool _running;
    private int _disposed;

    public RuntimeHttpServer(
        int requestedPort,
        ManualLogSource log,
        RuntimeLogBuffer logBuffer,
        Func<GameObject> hostObjectProvider)
    {
        _requestedPort = requestedPort;
        _log = log;
        _screenshots = new ScreenshotCaptureManager(log);
        _discovery = new RuntimeDiscoveryFile(log);
        _router = new RuntimeRequestRouter(log, logBuffer, _screenshots, hostObjectProvider);
    }

    public void Start()
    {
        if (_running)
            return;

        _listener = new TcpListener(IPAddress.Loopback, _requestedPort);
        _listener.Start();
        var boundPort = ((IPEndPoint)_listener.LocalEndpoint).Port;
        _discovery.Write(boundPort);
        _running = true;

        _acceptThread = new Thread(AcceptLoop)
        {
            Name = "Sfm.RuntimeControl.Accept",
            IsBackground = true,
        };
        _acceptThread.Start();
        _log.LogInfo($"RuntimeControl HTTP server listening on http://127.0.0.1:{boundPort} (discovery: {_discovery.FilePath})");
    }

    public void PumpMainThread(int maxRequests)
    {
        var budget = Math.Max(1, maxRequests);
        for (var i = 0; i < budget && _mainThreadQueue.TryDequeue(out var pending); i++)
        {
            if (pending.IsCancelled)
                continue;

            _router.ExecuteOnMainThread(pending.Request, pending.Complete);
        }

        _screenshots.Tick();
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;

        _running = false;
        _discovery.TryDeleteOwn();

        try
        {
            _listener?.Stop();
        }
        catch (Exception ex) when (ex is SocketException or ObjectDisposedException)
        {
            // Expected during socket shutdown.
        }

        foreach (var client in _activeClients.Keys)
        {
            try
            {
                client.Close();
            }
            catch (Exception ex) when (ex is SocketException or ObjectDisposedException or IOException)
            {
                // Expected during client teardown.
            }
        }

        _activeClients.Clear();
        _screenshots.CancelAll();

        while (_mainThreadQueue.TryDequeue(out var pending))
            pending.Complete(RuntimeResponse.Error(503, "RuntimeControl server stopped."));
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
            catch (Exception ex) when (ex is SocketException or ObjectDisposedException or InvalidOperationException)
            {
                if (!_running)
                    break;
                _log.LogWarning($"RuntimeControl accept error: {ex.Message}");
                continue;
            }

            _activeClients[client] = 0;
            if (!_running)
            {
                _activeClients.TryRemove(client, out _);
                try
                {
                    client.Close();
                }
                catch (Exception ex) when (ex is SocketException or ObjectDisposedException or IOException)
                {
                    // Expected during shutdown.
                }

                break;
            }

            ThreadPool.QueueUserWorkItem(_ => HandleClient(client));
        }
    }

    private void HandleClient(TcpClient client)
    {
        try
        {
            client.ReceiveTimeout = 10_000;
            client.SendTimeout = 10_000;
            using var stream = client.GetStream();

            if (!RuntimeHttpCodec.TryReadHttpRequest(stream, _discovery.TokenBytes, out var request, out var statusCode, out var error))
            {
                RuntimeHttpCodec.WriteResponse(stream, RuntimeResponse.Error(statusCode, error));
                return;
            }

            var response = DispatchRequest(request);
            RuntimeHttpCodec.WriteResponse(stream, response);
        }
        catch (Exception ex) when (ex is IOException or SocketException or ObjectDisposedException)
        {
            // Client disconnected or timed out.
        }
        catch (Exception ex)
        {
            _log.LogError($"RuntimeControl request error: {ex}");
        }
        finally
        {
            _activeClients.TryRemove(client, out _);
            try
            {
                client.Close();
            }
            catch (Exception ex) when (ex is SocketException or ObjectDisposedException or IOException)
            {
                // Ignore teardown error.
            }
        }
    }

    private RuntimeResponse DispatchRequest(ParsedHttpRequest request)
    {
        if (!RuntimeRequestRouter.IsSupportedRoute(request.Method, request.Path, out var methodNotAllowed, out var requiresMainThread))
        {
            return methodNotAllowed
                ? RuntimeResponse.Error(405, $"Method '{request.Method}' not allowed for '{request.Path}'.")
                : RuntimeResponse.Error(404, $"Unknown endpoint: {request.Path}");
        }

        if (!_running)
            return RuntimeResponse.Error(503, "RuntimeControl server stopped.");

        if (!requiresMainThread)
            return _router.ExecuteOffThread(request);

        using var pending = new PendingRequest(request);
        _mainThreadQueue.Enqueue(pending);
        if (!_running)
        {
            pending.Cancel();
            return RuntimeResponse.Error(503, "RuntimeControl server stopped.");
        }

        if (!pending.Wait(MainThreadTimeoutMs))
        {
            pending.Cancel();
            return RuntimeResponse.Error(504, $"Timed out after {MainThreadTimeoutMs}ms waiting for Unity main thread.");
        }

        return pending.Response;
    }

    private sealed class PendingRequest(ParsedHttpRequest request) : IDisposable
    {
        private readonly object _sync = new();
        private readonly ManualResetEventSlim _done = new(false);
        private int _completed;
        private bool _disposed;
        private volatile bool _cancelled;

        public ParsedHttpRequest Request { get; } = request;
        public bool IsCancelled => _cancelled;
        public RuntimeResponse Response { get; private set; } = RuntimeResponse.Error(500, "Request did not complete.");

        public void Complete(RuntimeResponse response)
        {
            if (Interlocked.Exchange(ref _completed, 1) != 0)
                return;

            Response = response;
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
