using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using CliWrap;
using CliWrap.Buffered;
using JetBrains.Annotations;
using Microsoft.Extensions.Logging;
using Sfm.Common.Services;
using Sfm.Common.Services.Config;
using Sfm.Tools.Services.Unity.Shaders;

namespace Sfm.Tools.Commands.Unity;

internal sealed record UnityShaderCheckOptions(
    string ContractPath,
    string ShaderPath,
    string? UnityDir,
    string? RepoRoot,
    int TimeoutSeconds,
    string? ProjectDir = null,
    string? ColorSpace = null,
    string? LightmapEncoding = null,
    string? DumpDxbcDir = null);

internal sealed record UnityDecompileDxbcOptions(
    string DxbcPath,
    string? BindingsPath,
    string? DecompilerPath);

[UsedImplicitly(ImplicitUseTargetFlags.WithMembers)]
internal sealed record UnityDecompileDxbcResult(
    string DxbcPath,
    bool DecompiledOk,
    string AnnotatedHlsl);

internal sealed class UnityShaderCheckService(
    RepoConfigService configService,
    UnityShaderDecompilerRunner decompilerRunner,
    UnityShaderHlslAnnotator hlslAnnotator,
    ILogger<UnityShaderCheckService> logger)
{
    private static readonly JsonSerializerOptions JsonReadOptions = new()
    {
        PropertyNameCaseInsensitive = true,
    };

    private readonly RepoConfigService _configService = configService;
    private readonly UnityShaderDecompilerRunner _decompilerRunner = decompilerRunner;
    private readonly UnityShaderHlslAnnotator _hlslAnnotator = hlslAnnotator;
    private readonly ILogger<UnityShaderCheckService> _logger = logger;

    public async Task<JsonObject> CheckAsync(
        UnityShaderCheckOptions options,
        CancellationToken cancellationToken)
    {
        var contractPath = Path.GetFullPath(options.ContractPath);
        if (!File.Exists(contractPath))
            throw new FileNotFoundException($"Shader contract file not found: '{contractPath}'.", contractPath);

        var shaderPath = Path.GetFullPath(options.ShaderPath);
        if (!File.Exists(shaderPath))
            throw new FileNotFoundException($"Candidate shader file not found: '{shaderPath}'.", shaderPath);

        var unityDir = ResolveUnityDir(options.UnityDir, options.RepoRoot, contractPath);
        var verifierDll = Path.Combine(AppContext.BaseDirectory, "shader-verifier", "Sfm.ShaderVerifier.dll");
        if (!File.Exists(verifierDll))
            throw new FileNotFoundException($"Sfm.ShaderVerifier.dll not found beside Sfm.Tools: '{verifierDll}'.", verifierDll);

        var contractDir = Path.GetDirectoryName(contractPath) ?? Directory.GetCurrentDirectory();
        var tempDir = Path.Combine(Path.GetTempPath(), $"sfm-shader-check-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            var contractNode = JsonNode.Parse(await File.ReadAllTextAsync(contractPath, Encoding.UTF8, cancellationToken))
                as JsonObject
                ?? throw new InvalidDataException($"Invalid shader contract JSON: '{contractPath}'.");

            if (contractNode["passes"] is JsonArray passes)
            {
                foreach (var passNode in passes)
                {
                    if (passNode?["variants"] is not JsonArray variants)
                        continue;

                    foreach (var vNode in variants)
                    {
                        if (vNode is not JsonObject vObj)
                            continue;

                        var vsPath = vObj["vsDxbc"]?.GetValue<string>();
                        var psPath = vObj["psDxbc"]?.GetValue<string>();
                        if (!string.IsNullOrEmpty(vsPath))
                            vObj["vsDxbcWin"] = await ToWinPathIfLinuxAsync(ResolveRelativeTo(vsPath, contractDir), cancellationToken);
                        if (!string.IsNullOrEmpty(psPath))
                            vObj["psDxbcWin"] = await ToWinPathIfLinuxAsync(ResolveRelativeTo(psPath, contractDir), cancellationToken);
                    }
                }
            }

            var tmpContractPath = Path.Combine(tempDir, "contract.win.json");
            var tmpResultPath = Path.Combine(tempDir, "result.json");
            await File.WriteAllTextAsync(tmpContractPath, contractNode.ToJsonString(), FileOps.Utf8NoBom, cancellationToken);

            var winUnityDir = await ToWinPathIfLinuxAsync(unityDir, cancellationToken);
            var winContractPath = await ToWinPathIfLinuxAsync(tmpContractPath, cancellationToken);
            var winShaderPath = await ToWinPathIfLinuxAsync(shaderPath, cancellationToken);
            var winResultPath = await ToWinPathIfLinuxAsync(tmpResultPath, cancellationToken);

            var verifierArgs = new List<string>
            {
                "--unity", winUnityDir,
                "--contract", winContractPath,
                "--shader", winShaderPath,
                "--out", winResultPath,
            };

            var projectDir = await ResolveOptionalProjectDirAsync(
                options.ProjectDir,
                options.RepoRoot,
                contractPath,
                cancellationToken);
            if (!string.IsNullOrWhiteSpace(projectDir))
            {
                verifierArgs.Add("--project");
                verifierArgs.Add(await ToWinPathIfLinuxAsync(projectDir, cancellationToken));
            }

            if (!string.IsNullOrWhiteSpace(options.ColorSpace))
            {
                verifierArgs.Add("--color-space");
                verifierArgs.Add(options.ColorSpace);
            }

            if (!string.IsNullOrWhiteSpace(options.LightmapEncoding))
            {
                verifierArgs.Add("--lightmap-encoding");
                verifierArgs.Add(options.LightmapEncoding);
            }

            if (!string.IsNullOrWhiteSpace(options.DumpDxbcDir))
            {
                var dumpDir = Path.GetFullPath(options.DumpDxbcDir);
                Directory.CreateDirectory(dumpDir);
                verifierArgs.Add("--dump-dxbc-dir");
                verifierArgs.Add(await ToWinPathIfLinuxAsync(dumpDir, cancellationToken));
            }

            var timeout = TimeSpan.FromSeconds(Math.Clamp(options.TimeoutSeconds, 10, 600));
            var winVerifierDll = await ToWinPathIfLinuxAsync(verifierDll, cancellationToken);
            var dotnetArgs = new List<string>(verifierArgs.Count + 1) { winVerifierDll };
            dotnetArgs.AddRange(verifierArgs);

            BufferedCommandResult runResult;
            try
            {
                runResult = OperatingSystem.IsLinux()
                    ? await WslInterop.RunWindowsExeAsync(
                        "dotnet.exe",
                        dotnetArgs,
                        timeout: timeout,
                        validation: CommandResultValidation.None,
                        cancellationToken: cancellationToken)
                    : await WslInterop.RunExeAsync(
                        "dotnet",
                        dotnetArgs,
                        isWindowsExe: false,
                        timeout: timeout,
                        validation: CommandResultValidation.None,
                        cancellationToken: cancellationToken);
            }
            catch (OperationCanceledException ex) when (!cancellationToken.IsCancellationRequested)
            {
                throw new TimeoutException($"Sfm.ShaderVerifier timed out after {timeout.TotalSeconds:0}s.", ex);
            }

            if (!File.Exists(tmpResultPath))
            {
                var detail = string.IsNullOrWhiteSpace(runResult.StandardError)
                    ? runResult.StandardOutput
                    : runResult.StandardError;
                throw new InvalidOperationException(
                    $"Sfm.ShaderVerifier produced no output (exit={runResult.ExitCode}): {detail}");
            }

            var resultJson = await File.ReadAllTextAsync(tmpResultPath, Encoding.UTF8, cancellationToken);
            var parsed = JsonNode.Parse(resultJson) as JsonObject
                ?? throw new InvalidDataException("Failed to deserialize Sfm.ShaderVerifier JSON output.");

            var passed = parsed["passed"]?.GetValue<bool>() == true;
            var shader = parsed["shader"]?.GetValue<string>() ?? "";
            var variantsCount = (parsed["variants"] as JsonArray)?.Count ?? 0;
            var elapsedMs = parsed["elapsedMs"]?.GetValue<long>() ?? 0;

            _logger.LogInformation(
                "Shader check {Status}: {Shader} ({Variants} variants, {ElapsedMs} ms)",
                passed ? "PASS" : "FAIL",
                shader,
                variantsCount,
                elapsedMs);

            return parsed;
        }
        finally
        {
            FileOps.TryDeleteDirectory(tempDir);
        }
    }

    private string ResolveUnityDir(string? explicitUnityDir, string? repoRoot, string fallbackProbePath)
    {
        if (!string.IsNullOrWhiteSpace(explicitUnityDir))
            return explicitUnityDir;

        var resolvedRoot = _configService.FindRepoRoot(repoRoot ?? Path.GetDirectoryName(fallbackProbePath));
        var config = _configService.Load(resolvedRoot);
        if (!config.TryBind<string>("unityProject.unityExe", out var unityExe) || string.IsNullOrWhiteSpace(unityExe))
        {
            throw new InvalidOperationException(
                "Unity Editor directory not provided (--unity-dir) and 'unityProject.unityExe' is not configured in game.local.yaml.");
        }

        // unityExe is typically .../2022.3.62f2/Editor/Unity.exe -> return .../2022.3.62f2
        var normalized = unityExe.Replace('\\', '/');
        var editorDir = Path.GetDirectoryName(normalized);
        var rootDir = string.IsNullOrEmpty(editorDir) ? null : Path.GetDirectoryName(editorDir);
        return string.IsNullOrEmpty(rootDir) ? unityExe : rootDir;
    }

    private async Task<string?> ResolveOptionalProjectDirAsync(
        string? explicitProjectDir,
        string? repoRoot,
        string fallbackProbePath,
        CancellationToken cancellationToken)
    {
        if (!string.IsNullOrWhiteSpace(explicitProjectDir))
        {
            var hostPath = await ResolveHostPathAsync(explicitProjectDir, baseDir: null, cancellationToken);
            if (!Directory.Exists(hostPath))
                throw new DirectoryNotFoundException($"Unity project directory not found: '{explicitProjectDir}'.");
            return hostPath;
        }

        try
        {
            var resolvedRoot = _configService.FindRepoRoot(repoRoot ?? Path.GetDirectoryName(fallbackProbePath));
            var config = _configService.Load(resolvedRoot);
            if (config.TryBind<string>("unityProject.localDir", out var localDir) && !string.IsNullOrWhiteSpace(localDir))
            {
                var hostPath = await ResolveHostPathAsync(localDir, baseDir: resolvedRoot, cancellationToken);
                if (Directory.Exists(hostPath))
                    return hostPath;
            }
        }
        catch (ConfigUsageException)
        {
        }

        return null;
    }

    public async Task<UnityDecompileDxbcResult> DecompileDxbcAsync(
        UnityDecompileDxbcOptions options,
        CancellationToken cancellationToken)
    {
        var dxbcPath = Path.GetFullPath(options.DxbcPath);
        if (!File.Exists(dxbcPath))
            throw new FileNotFoundException($"DXBC file not found: '{dxbcPath}'.", dxbcPath);

        string? bindingsPath = null;
        if (!string.IsNullOrWhiteSpace(options.BindingsPath))
        {
            bindingsPath = Path.GetFullPath(options.BindingsPath);
            if (!File.Exists(bindingsPath))
                throw new FileNotFoundException($"Shader bindings file not found: '{bindingsPath}'.", bindingsPath);
        }

        var decompilerPath = ResolveDecompilerPath(options.DecompilerPath, Path.GetDirectoryName(dxbcPath));
        if (string.IsNullOrEmpty(decompilerPath) || !File.Exists(decompilerPath))
        {
            throw new FileNotFoundException(
                "3Dmigoto cmd_Decompiler.exe not found. Run ./vendor/3dmigoto/fetch.sh or pass --decompiler.",
                decompilerPath);
        }

        var tempDir = Path.Combine(Path.GetTempPath(), $"sfm-dxbc-inspect-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            var localDxbc = Path.Combine(tempDir, "target.dxbc");
            File.Copy(dxbcPath, localDxbc, overwrite: true);

            var (ok, _) = await _decompilerRunner.DecompileBatchAsync(decompilerPath, [localDxbc], cancellationToken);
            var rawHlslPath = Path.Combine(tempDir, "target" + UnityShaderFileNames.DecompiledHlslSuffix);
            if (ok == 0 || !File.Exists(rawHlslPath))
                return new UnityDecompileDxbcResult(dxbcPath, false, "");

            var rawHlsl = await File.ReadAllTextAsync(rawHlslPath, Encoding.UTF8, cancellationToken);
            if (bindingsPath is not null)
            {
                var bindingsJson = await File.ReadAllTextAsync(bindingsPath, Encoding.UTF8, cancellationToken);
                var parameters = JsonSerializer.Deserialize<ShaderSubProgramParams>(bindingsJson, JsonReadOptions);
                if (parameters is not null)
                    rawHlsl = _hlslAnnotator.AnnotateHlsl(rawHlsl, parameters);
            }

            return new UnityDecompileDxbcResult(dxbcPath, true, rawHlsl);
        }
        finally
        {
            FileOps.TryDeleteDirectory(tempDir);
        }
    }

    private string? ResolveDecompilerPath(string? explicitPath, string? fallbackStartDir)
    {
        if (!string.IsNullOrWhiteSpace(explicitPath))
            return Path.GetFullPath(explicitPath);

        foreach (var probe in new[] { fallbackStartDir, AppContext.BaseDirectory })
        {
            try
            {
                var root = _configService.FindRepoRoot(probe);
                var candidate = Path.Combine(root, "vendor", "3dmigoto", "install", "cmd_Decompiler.exe");
                if (File.Exists(candidate))
                    return candidate;
            }
            catch (ConfigUsageException)
            {
            }
        }

        return null;
    }

    private static string ResolveRelativeTo(string path, string baseDir) =>
        Path.IsPathRooted(path) || WslInterop.IsWindowsPath(path) ? path : Path.Combine(baseDir, path);

    private static async Task<string> ResolveHostPathAsync(
        string path,
        string? baseDir,
        CancellationToken cancellationToken)
    {
        if (OperatingSystem.IsLinux() && WslInterop.IsWindowsPath(path))
            return await WslInterop.ToWslPathAsync(path, cancellationToken);

        return Path.IsPathRooted(path) || baseDir is null
            ? Path.GetFullPath(path)
            : Path.GetFullPath(Path.Combine(baseDir, path));
    }

    private static async Task<string> ToWinPathIfLinuxAsync(string path, CancellationToken cancellationToken)
    {
        if (!OperatingSystem.IsLinux() || WslInterop.IsWindowsPath(path))
            return path;

        return await WslInterop.ToWindowsPathAsync(Path.GetFullPath(path), cancellationToken);
    }
}
