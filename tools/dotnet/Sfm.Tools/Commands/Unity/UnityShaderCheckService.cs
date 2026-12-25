using System.Globalization;
using System.Text;
using System.Text.Json;
using CliWrap;
using CliWrap.Buffered;
using JetBrains.Annotations;
using Microsoft.Extensions.Logging;
using Sfm.Common.Models;
using Sfm.Common.Services;
using Sfm.Common.Services.Config;
using Sfm.Tools.Services.Unity;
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
    string? DumpDxbcDir = null,
    int? GraphicsTier = null);

internal sealed record UnityComputeCheckOptions(
    string ContractPath,
    string ComputePath,
    string? UnityDir,
    string? RepoRoot,
    int TimeoutSeconds,
    string? ProjectDir = null,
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
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
    };

    private readonly RepoConfigService _configService = configService;
    private readonly UnityShaderDecompilerRunner _decompilerRunner = decompilerRunner;
    private readonly UnityShaderHlslAnnotator _hlslAnnotator = hlslAnnotator;
    private readonly ILogger<UnityShaderCheckService> _logger = logger;

    public async Task<ShaderVerificationReport> CheckAsync(
        UnityShaderCheckOptions options,
        CancellationToken cancellationToken)
    {
        var contractPath = Path.GetFullPath(options.ContractPath);
        if (!File.Exists(contractPath))
            throw new FileNotFoundException($"Shader contract file not found: '{contractPath}'.", contractPath);

        var shaderPath = Path.GetFullPath(options.ShaderPath);
        if (!File.Exists(shaderPath))
            throw new FileNotFoundException($"Candidate shader file not found: '{shaderPath}'.", shaderPath);

        if (options.GraphicsTier is { } tier && tier is < 1 or > 3)
            throw new ArgumentOutOfRangeException(nameof(options), $"Invalid --graphics-tier '{tier}'. Expected 1, 2, or 3.");

        var unityDir = await UnityToolPaths.ResolveUnityEditorRootAsync(
            _configService,
            options.UnityDir,
            options.RepoRoot,
            Path.GetDirectoryName(contractPath),
            cancellationToken);
        var verifierDll = ResolveVerifierDll();

        var contractDir = Path.GetDirectoryName(contractPath) ?? Directory.GetCurrentDirectory();
        var tempDir = Path.Combine(Path.GetTempPath(), $"sfm-shader-check-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            var rawContractJson = await File.ReadAllTextAsync(contractPath, Encoding.UTF8, cancellationToken);
            var contract = JsonSerializer.Deserialize<ShaderContractDocument>(rawContractJson, JsonOptions)
                ?? throw new InvalidDataException($"Invalid shader contract JSON: '{contractPath}'.");

            var dirCache = new Dictionary<string, string>(StringComparer.Ordinal);
            var translatedPasses = new List<ShaderContractPass>(contract.Passes.Count);
            foreach (var pass in contract.Passes)
            {
                if (pass.Variants is null || pass.Variants.Count == 0)
                {
                    translatedPasses.Add(pass);
                    continue;
                }

                var translatedVariants = new List<ShaderContractVariant>(pass.Variants.Count);
                foreach (var variant in pass.Variants)
                {
                    var vsDxbc = await TranslateOptionalPathAsync(variant.VsDxbc, contractDir, dirCache, cancellationToken);
                    var psDxbc = await TranslateOptionalPathAsync(variant.PsDxbc, contractDir, dirCache, cancellationToken);
                    var gsDxbc = await TranslateOptionalPathAsync(variant.GsDxbc, contractDir, dirCache, cancellationToken);
                    var hsDxbc = await TranslateOptionalPathAsync(variant.HsDxbc, contractDir, dirCache, cancellationToken);
                    var dsDxbc = await TranslateOptionalPathAsync(variant.DsDxbc, contractDir, dirCache, cancellationToken);
                    translatedVariants.Add(variant with
                    {
                        VsDxbc = vsDxbc ?? variant.VsDxbc,
                        PsDxbc = psDxbc ?? variant.PsDxbc,
                        GsDxbc = gsDxbc,
                        HsDxbc = hsDxbc,
                        DsDxbc = dsDxbc,
                    });
                }

                translatedPasses.Add(pass with { Variants = translatedVariants });
            }

            var translatedContract = contract with
            {
                Passes = translatedPasses,
                GraphicsTier = options.GraphicsTier ?? contract.GraphicsTier,
            };
            var tmpContractPath = Path.Combine(tempDir, "contract.json");
            var tmpResultPath = Path.Combine(tempDir, "result.json");
            await File.WriteAllTextAsync(
                tmpContractPath,
                JsonSerializer.Serialize(translatedContract, JsonOptions),
                FileOps.Utf8NoBom,
                cancellationToken);

            var winUnityDir = await WslInterop.ToWindowsPathIfLinuxAsync(unityDir, cancellationToken);
            var winContractPath = await WslInterop.ToWindowsPathCachedAsync(tmpContractPath, dirCache, cancellationToken);
            var winShaderPath = await WslInterop.ToWindowsPathCachedAsync(shaderPath, dirCache, cancellationToken);
            var winResultPath = await WslInterop.ToWindowsPathCachedAsync(tmpResultPath, dirCache, cancellationToken);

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
                verifierArgs.Add(await WslInterop.ToWindowsPathIfLinuxAsync(projectDir, cancellationToken));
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

            if (options.GraphicsTier is { } graphicsTier)
            {
                verifierArgs.Add("--graphics-tier");
                verifierArgs.Add(graphicsTier.ToString(CultureInfo.InvariantCulture));
            }

            if (!string.IsNullOrWhiteSpace(options.DumpDxbcDir))
            {
                var dumpDir = Path.GetFullPath(options.DumpDxbcDir);
                Directory.CreateDirectory(dumpDir);
                verifierArgs.Add("--dump-dxbc-dir");
                verifierArgs.Add(await WslInterop.ToWindowsPathIfLinuxAsync(dumpDir, cancellationToken));
            }

            var runResult = await RunVerifierAsync(verifierDll, verifierArgs, options.TimeoutSeconds, cancellationToken);
            if (!File.Exists(tmpResultPath))
            {
                var detail = string.IsNullOrWhiteSpace(runResult.StandardError)
                    ? runResult.StandardOutput
                    : runResult.StandardError;
                throw new InvalidOperationException(
                    $"Sfm.ShaderVerifier produced no output (exit={runResult.ExitCode}): {detail}");
            }

            var resultJson = await File.ReadAllTextAsync(tmpResultPath, Encoding.UTF8, cancellationToken);
            var report = JsonSerializer.Deserialize<ShaderVerificationReport>(resultJson, JsonOptions)
                ?? throw new InvalidDataException("Failed to deserialize Sfm.ShaderVerifier JSON output.");

            _logger.LogInformation(
                "Shader check {Status}: {Shader} ({Variants} variants, {ElapsedMs} ms)",
                report.Passed ? "PASS" : "FAIL",
                report.Shader,
                report.Variants.Count,
                report.ElapsedMs);

            return report;
        }
        finally
        {
            FileOps.TryDeleteDirectory(tempDir);
        }
    }

    public async Task<ComputeVerificationReport> CheckComputeAsync(
        UnityComputeCheckOptions options,
        CancellationToken cancellationToken)
    {
        var contractPath = Path.GetFullPath(options.ContractPath);
        if (!File.Exists(contractPath))
            throw new FileNotFoundException($"Compute contract file not found: '{contractPath}'.", contractPath);

        var computePath = Path.GetFullPath(options.ComputePath);
        if (!File.Exists(computePath))
            throw new FileNotFoundException($"Candidate compute shader file not found: '{computePath}'.", computePath);

        var unityDir = await UnityToolPaths.ResolveUnityEditorRootAsync(
            _configService,
            options.UnityDir,
            options.RepoRoot,
            Path.GetDirectoryName(contractPath),
            cancellationToken);
        var verifierDll = ResolveVerifierDll();

        var contractDir = Path.GetDirectoryName(contractPath) ?? Directory.GetCurrentDirectory();
        var tempDir = Path.Combine(Path.GetTempPath(), $"sfm-compute-check-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            var rawContractJson = await File.ReadAllTextAsync(contractPath, Encoding.UTF8, cancellationToken);
            var contract = JsonSerializer.Deserialize<ComputeContractDocument>(rawContractJson, JsonOptions)
                ?? throw new InvalidDataException($"Invalid compute contract JSON: '{contractPath}'.");

            var dirCache = new Dictionary<string, string>(StringComparer.Ordinal);
            var translatedKernels = new List<ComputeContractKernel>(contract.Kernels.Count);
            foreach (var kernel in contract.Kernels)
            {
                var csDxbc = await TranslateOptionalPathAsync(kernel.CsDxbc, contractDir, dirCache, cancellationToken);
                translatedKernels.Add(kernel with { CsDxbc = csDxbc ?? kernel.CsDxbc });
            }

            var translatedContract = contract with { Kernels = translatedKernels };
            var tmpContractPath = Path.Combine(tempDir, "compute-contract.json");
            var tmpResultPath = Path.Combine(tempDir, "compute-result.json");
            await File.WriteAllTextAsync(
                tmpContractPath,
                JsonSerializer.Serialize(translatedContract, JsonOptions),
                FileOps.Utf8NoBom,
                cancellationToken);

            var winUnityDir = await WslInterop.ToWindowsPathIfLinuxAsync(unityDir, cancellationToken);
            var winContractPath = await WslInterop.ToWindowsPathCachedAsync(tmpContractPath, dirCache, cancellationToken);
            var winComputePath = await WslInterop.ToWindowsPathCachedAsync(computePath, dirCache, cancellationToken);
            var winResultPath = await WslInterop.ToWindowsPathCachedAsync(tmpResultPath, dirCache, cancellationToken);

            var verifierArgs = new List<string>
            {
                "--mode", "compute",
                "--unity", winUnityDir,
                "--contract", winContractPath,
                "--shader", winComputePath,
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
                verifierArgs.Add(await WslInterop.ToWindowsPathIfLinuxAsync(projectDir, cancellationToken));
            }

            if (!string.IsNullOrWhiteSpace(options.DumpDxbcDir))
            {
                var dumpDir = Path.GetFullPath(options.DumpDxbcDir);
                Directory.CreateDirectory(dumpDir);
                verifierArgs.Add("--dump-dxbc-dir");
                verifierArgs.Add(await WslInterop.ToWindowsPathIfLinuxAsync(dumpDir, cancellationToken));
            }

            var runResult = await RunVerifierAsync(verifierDll, verifierArgs, options.TimeoutSeconds, cancellationToken);
            if (!File.Exists(tmpResultPath))
            {
                var detail = string.IsNullOrWhiteSpace(runResult.StandardError)
                    ? runResult.StandardOutput
                    : runResult.StandardError;
                throw new InvalidOperationException(
                    $"Sfm.ShaderVerifier (--mode compute) produced no output (exit={runResult.ExitCode}): {detail}");
            }

            var resultJson = await File.ReadAllTextAsync(tmpResultPath, Encoding.UTF8, cancellationToken);
            var report = JsonSerializer.Deserialize<ComputeVerificationReport>(resultJson, JsonOptions)
                ?? throw new InvalidDataException("Failed to deserialize Sfm.ShaderVerifier compute JSON output.");

            _logger.LogInformation(
                "Compute check {Status}: {Shader} ({Kernels} kernels, {ElapsedMs} ms)",
                report.Passed ? "PASS" : "FAIL",
                report.Shader,
                report.Kernels.Count,
                report.ElapsedMs);

            return report;
        }
        finally
        {
            FileOps.TryDeleteDirectory(tempDir);
        }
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

        var decompilerPath = UnityToolPaths.ResolveDecompilerPath(
            _configService,
            options.DecompilerPath,
            Path.GetDirectoryName(dxbcPath));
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
                var parameters = JsonSerializer.Deserialize<ShaderStageParams>(bindingsJson, JsonOptions);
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

    private static string ResolveVerifierDll()
    {
        var verifierDll = Path.Combine(AppContext.BaseDirectory, "shader-verifier", "Sfm.ShaderVerifier.dll");
        if (!File.Exists(verifierDll))
            throw new FileNotFoundException($"Sfm.ShaderVerifier.dll not found beside Sfm.Tools: '{verifierDll}'.", verifierDll);
        return verifierDll;
    }

    private static async Task<BufferedCommandResult> RunVerifierAsync(
        string verifierDll,
        List<string> verifierArgs,
        int timeoutSeconds,
        CancellationToken cancellationToken)
    {
        var timeout = TimeSpan.FromSeconds(Math.Clamp(timeoutSeconds, 10, 600));
        var winVerifierDll = await WslInterop.ToWindowsPathIfLinuxAsync(verifierDll, cancellationToken);
        var dotnetArgs = new List<string>(verifierArgs.Count + 1) { winVerifierDll };
        dotnetArgs.AddRange(verifierArgs);

        try
        {
            return OperatingSystem.IsLinux()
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
    }

    private static async Task<string?> TranslateOptionalPathAsync(
        string? rawPath,
        string contractDir,
        Dictionary<string, string> dirCache,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrEmpty(rawPath))
            return rawPath;
        return await WslInterop.ToWindowsPathCachedAsync(ResolveRelativeTo(rawPath, contractDir), dirCache, cancellationToken);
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

    private static string ResolveRelativeTo(string path, string baseDir) =>
        Path.IsPathRooted(path) || WslInterop.IsWindowsPath(path) ? path : Path.Combine(baseDir, path);

    private static async Task<string> ResolveHostPathAsync(
        string path,
        string? baseDir,
        CancellationToken cancellationToken)
    {
        var resolved = await WslInterop.ResolveHostPathAsync(path, cancellationToken);
        return Path.IsPathRooted(resolved) || baseDir is null
            ? Path.GetFullPath(resolved)
            : Path.GetFullPath(Path.Combine(baseDir, resolved));
    }
}
