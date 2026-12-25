using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using JetBrains.Annotations;
using Sfm.UnityShaderCompiler.Protocols;
using Sfm.UnityShaderCompiler.Wire;

namespace Sfm.UnityShaderCompiler;

public sealed class UnityShaderCompilerClient : IDisposable
{
    private readonly Process? _process;
    private readonly TcpListener? _listener;
    private readonly Socket? _socket;
    private readonly UscSocketChannel? _channel;
    private readonly IUscProtocol _protocol;
    private readonly string _logPath;
    private readonly bool _gammaColorSpace;
    private readonly string? _lightmapEncoding;
    private readonly UscGraphicsTier _graphicsTier;
    private readonly string[] _platformKeywords;
    private bool _disposed;

    public string DataDir { get; }

    public string CgIncludes { get; }

    [UsedImplicitly]
    public UscVersion Version { get; }

    [UsedImplicitly]
    public UscDetectedProtocol DetectedProtocol { get; }

    [UsedImplicitly]
    public string ProtocolName => _protocol.ProtocolName;

    [UsedImplicitly]
    public UscGraphicsTier GraphicsTier => _graphicsTier;

    public UnityShaderCompilerClient(
        string unityDir,
        bool gammaColorSpace = false,
        string? lightmapEncoding = null,
        UscGraphicsTier graphicsTier = UscGraphicsTier.Tier3)
    {
        _gammaColorSpace = gammaColorSpace;
        _lightmapEncoding = lightmapEncoding;
        _graphicsTier = graphicsTier;

        DataDir = Directory.Exists(Path.Combine(unityDir, "Editor", "Data"))
            ? Path.Combine(unityDir, "Editor", "Data")
            : unityDir;

        var uscExe = Path.Combine(DataDir, "Tools", "UnityShaderCompiler.exe");
        if (!File.Exists(uscExe))
            throw new FileNotFoundException("UnityShaderCompiler.exe not found", uscExe);

        var fileVersion = FileVersionInfo.GetVersionInfo(uscExe);
        Version = new UscVersion(fileVersion.FileMajorPart, fileVersion.FileMinorPart, fileVersion.FileBuildPart);
        DetectedProtocol = UscBinaryDetector.Detect(uscExe);

        CgIncludes = Directory.Exists(Path.Combine(DataDir, "CGIncludes"))
            ? Path.Combine(DataDir, "CGIncludes")
            : Path.Combine(DataDir, "Resources", "CGIncludes");

        _listener = new TcpListener(IPAddress.Loopback, 0);
        _logPath = string.Empty;
        try
        {
            _listener.Start(4);
            var port = ((IPEndPoint)_listener.LocalEndpoint).Port;

            _logPath = Path.Combine(Path.GetTempPath(), $"sfm_usc_{Environment.ProcessId}_{port}.log");
            var psi = new ProcessStartInfo
            {
                FileName = uscExe,
                UseShellExecute = false,
                CreateNoWindow = true,
            };
            psi.ArgumentList.Add(DataDir);
            psi.ArgumentList.Add(_logPath);
            psi.ArgumentList.Add(port.ToString(CultureInfo.InvariantCulture));
            _process = Process.Start(psi) ?? throw new InvalidOperationException("Failed to start UnityShaderCompiler.exe");

            if (!_listener.Pending())
            {
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
                var acceptTask = _listener.AcceptSocketAsync(cts.Token).AsTask();
                var exitTask = _process.WaitForExitAsync(cts.Token);
                var winner = Task.WhenAny(acceptTask, exitTask).GetAwaiter().GetResult();
                if (winner == exitTask)
                    throw new InvalidOperationException($"UnityShaderCompiler.exe exited prematurely with code {_process.ExitCode}");
                if (!acceptTask.IsCompletedSuccessfully)
                    throw new TimeoutException("Timed out waiting for UnityShaderCompiler.exe connection");
                _socket = acceptTask.Result;
            }
            else
            {
                _socket = _listener.AcceptSocket();
            }

            _listener.Stop();
            _socket.NoDelay = true;

            _channel = new UscSocketChannel(_socket);
            _protocol = UscBinaryDetector.CreateProtocol(DetectedProtocol, _channel);
            _platformKeywords = UscResponseParser.BuildPlatformKeywords(
                _gammaColorSpace,
                _lightmapEncoding,
                _protocol.DefaultLightmapRgbM,
                _graphicsTier);
            _protocol.Handshake();
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    public UscInitializeResult InitializeCompiler(
        IReadOnlyList<string> includePaths,
        IReadOnlyDictionary<string, string> packageRedirects,
        string yamlConfig = "")
    {
        return _protocol.InitializeCompiler(includePaths, packageRedirects, yamlConfig);
    }

    public UscPreprocessResult Preprocess(
        string source,
        string? includeBaseDir = null,
        string? relFilePath = null,
        UscPlatform buildPlatform = UscPlatform.D3D11)
    {
        var baseDir = (includeBaseDir ?? CgIncludes).Replace('\\', '/');
        var relFile = (relFilePath ?? CgIncludes).Replace('\\', '/');
        return _protocol.Preprocess(source, baseDir, relFile, buildPlatform);
    }

    [UsedImplicitly]
    public UscCompileResult CompileSnippet(
        string snippetBody,
        UscShaderStage stage,
        IReadOnlyList<string> keywords,
        string? includeBaseDir = null,
        string? relFilePath = null,
        UscPlatform platform = UscPlatform.D3D11,
        ulong requirements = 0,
        UscSourceLanguage sourceLanguage = UscSourceLanguage.Cg,
        ulong compileFlags = 0,
        UscGraphicsTier? graphicsTier = null,
        int startLine = 0,
        UscToolchain toolchain = UscToolchain.Default)
    {
        var baseDir = (includeBaseDir ?? CgIncludes).Replace('\\', '/');
        var relFile = (relFilePath ?? CgIncludes).Replace('\\', '/');
        var effectiveTier = graphicsTier ?? _graphicsTier;
        var platformKeywords = ResolvePlatformKeywords(effectiveTier);
        return _protocol.CompileSnippet(
            snippetBody,
            stage,
            platformKeywords,
            keywords,
            baseDir,
            relFile,
            platform,
            requirements,
            sourceLanguage,
            compileFlags,
            effectiveTier,
            startLine,
            toolchain);
    }

    [UsedImplicitly]
    public UscCompileResult CompileSnippet(
        UscSnippet snippet,
        UscShaderStage stage,
        IReadOnlyList<string> keywords,
        string? includeBaseDir = null,
        string? relFilePath = null,
        UscPlatform platform = UscPlatform.D3D11,
        UscGraphicsTier? graphicsTier = null,
        UscToolchain toolchain = UscToolchain.Default)
    {
        var baseDir = (includeBaseDir ?? CgIncludes).Replace('\\', '/');
        var relFile = (relFilePath ?? CgIncludes).Replace('\\', '/');
        var effectiveTier = graphicsTier ?? _graphicsTier;
        var platformKeywords = ResolvePlatformKeywords(effectiveTier);
        var effectiveRequirements = snippet.ResolveRequirements(platformKeywords, keywords);
        return _protocol.CompileSnippet(
            snippet.Text,
            stage,
            platformKeywords,
            keywords,
            baseDir,
            relFile,
            platform,
            effectiveRequirements,
            snippet.SourceLanguage,
            snippet.CompileFlags,
            effectiveTier,
            snippet.StartLine,
            toolchain);
    }

    [UsedImplicitly]
    public UscPreprocessComputeResult PreprocessCompute(
        string source,
        string? fileName = null,
        UscPlatform buildPlatform = UscPlatform.D3D11,
        UscGraphicsTier? graphicsTier = null)
    {
        var resolvedFile = (fileName ?? Path.Combine(CgIncludes, "shader.compute")).Replace('\\', '/');
        var platformKeywords = ResolvePlatformKeywords(graphicsTier ?? _graphicsTier);
        return _protocol.PreprocessCompute(source, resolvedFile, platformKeywords, buildPlatform);
    }

    [UsedImplicitly]
    public UscCompileComputeResult CompileComputeKernel(
        string source,
        string kernelName,
        IReadOnlyList<string> keywords,
        string? fileName = null,
        IReadOnlyDictionary<string, string>? kernelMacros = null,
        UscPlatform platform = UscPlatform.D3D11,
        UscPlatform buildPlatform = UscPlatform.D3D11,
        ulong compileFlags = 0,
        ulong requirements = 0,
        uint forceDxc = 0,
        uint forceFxc = 0,
        UscGraphicsTier? graphicsTier = null,
        UscToolchain toolchain = UscToolchain.Default)
    {
        var resolvedFile = (fileName ?? Path.Combine(CgIncludes, "shader.compute")).Replace('\\', '/');
        var platformKeywords = ResolvePlatformKeywords(graphicsTier ?? _graphicsTier);
        return _protocol.CompileComputeKernel(
            source,
            resolvedFile,
            kernelName,
            platformKeywords,
            keywords,
            kernelMacros,
            platform,
            buildPlatform,
            compileFlags,
            requirements,
            forceDxc,
            forceFxc,
            toolchain);
    }

    private string[] ResolvePlatformKeywords(UscGraphicsTier tier) =>
        tier == _graphicsTier
            ? _platformKeywords
            : UscResponseParser.BuildPlatformKeywords(
                _gammaColorSpace,
                _lightmapEncoding,
                _protocol.DefaultLightmapRgbM,
                tier);

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;

        try
        {
            if (_socket is { Connected: true })
                _protocol.Shutdown();
        }
        catch (IOException)
        {
        }
        catch (SocketException)
        {
        }
        catch (ObjectDisposedException)
        {
        }

        try
        {
            _channel?.Dispose();
        }
        catch (IOException)
        {
        }
        catch (SocketException)
        {
        }
        catch (ObjectDisposedException)
        {
        }

        try
        {
            _socket?.Close();
        }
        catch (SocketException)
        {
        }
        catch (ObjectDisposedException)
        {
        }

        try
        {
            _listener?.Stop();
        }
        catch (SocketException)
        {
        }
        catch (ObjectDisposedException)
        {
        }

        if (_process is not null)
        {
            try
            {
                if (!_process.HasExited && !_process.WaitForExit(1000))
                {
                    _process.Kill();
                    _process.WaitForExit(1000);
                }
            }
            catch (InvalidOperationException)
            {
            }
            catch (Win32Exception)
            {
            }

            _process.Dispose();
        }

        try
        {
            if (!string.IsNullOrEmpty(_logPath) && File.Exists(_logPath))
                File.Delete(_logPath);
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }
}
