using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using Sfm.Common.Models;
using Sfm.ShaderVerifier.Models;
using Sfm.ShaderVerifier.Validation;
using Sfm.ShaderVerifier.Warp;
using Sfm.UnityShaderCompiler;

namespace Sfm.ShaderVerifier;

internal static class ComputeVerificationRunner
{
    private static readonly JsonSerializerOptions JsonReadOptions = new()
    {
        PropertyNameCaseInsensitive = true,
    };

    public static ComputeVerificationReport Run(ShaderVerificationRequest request)
    {
        if (!string.IsNullOrEmpty(request.DumpDxbcDir))
            Directory.CreateDirectory(request.DumpDxbcDir);

        var sw = Stopwatch.StartNew();
        var fullContractPath = Path.GetFullPath(request.ContractPath);
        var contractDir = Path.GetDirectoryName(fullContractPath) ?? string.Empty;
        var contractJson = File.ReadAllText(fullContractPath, Encoding.UTF8);
        var contract = JsonSerializer.Deserialize<ComputeContractDocument>(contractJson, JsonReadOptions)
            ?? throw new InvalidDataException($"Failed to parse compute contract JSON: '{request.ContractPath}'.");

        var fullShaderPath = Path.GetFullPath(request.ShaderPath);
        var computeSource = File.ReadAllText(fullShaderPath, Encoding.UTF8);

        var globalErrors = new List<string>();
        var kernelReports = new List<ComputeKernelVerificationReport>();

        var resolvedProjectRoot =
            (!string.IsNullOrEmpty(request.ProjectDir) && Directory.Exists(request.ProjectDir)
                ? Path.TrimEndingDirectorySeparator(Path.GetFullPath(request.ProjectDir))
                : null)
            ?? UnityProjectEnvironment.FindEnclosingUnityProject(fullShaderPath);
        var gammaColorSpace = UnityProjectEnvironment.ResolveGammaColorSpace(request.ColorSpace, resolvedProjectRoot);
        var resolvedLightmapEncoding =
            UnityProjectEnvironment.ResolveLightmapEncoding(request.LightmapEncoding, resolvedProjectRoot);
        var effectiveTier = request.GraphicsTier switch
        {
            1 => UscGraphicsTier.Tier1,
            2 => UscGraphicsTier.Tier2,
            3 or null => UscGraphicsTier.Tier3,
            _ => throw new ArgumentOutOfRangeException(
                nameof(request),
                $"Invalid graphics tier {request.GraphicsTier}. Expected 1, 2, or 3."),
        };

        using var usc = new UnityShaderCompilerClient(
            request.UnityDir,
            gammaColorSpace,
            resolvedLightmapEncoding,
            effectiveTier);
        using var warp = new ComputeWarpEvaluator();

        var (_, relShaderFile, includePaths) =
            ShaderVerificationRunner.ResolveIncludeLayout(fullShaderPath, resolvedProjectRoot, usc.CgIncludes);
        var packageRedirects = UnityProjectEnvironment.CollectPackageRedirects(resolvedProjectRoot, usc.DataDir);
        usc.InitializeCompiler(includePaths, packageRedirects);

        var pp = usc.PreprocessCompute(computeSource, fullShaderPath, UscPlatform.D3D11, effectiveTier);
        var hardPpErrs = pp.Errors
            .Where(e => e.Level >= (int)UscErrorSeverity.Error)
            .Select(e => $"L{e.Line}: {e.Message}")
            .ToList();

        if (!pp.Ok || hardPpErrs.Count > 0)
        {
            globalErrors.Add("PreprocessCompute failed: " + string.Join("; ", hardPpErrs));
        }
        else
        {
            var compileSource = string.IsNullOrEmpty(pp.PreprocessedSource)
                ? computeSource
                : pp.PreprocessedSource;
            var kernelInfoByName = new Dictionary<string, UscComputeKernelInfo>(StringComparer.Ordinal);
            foreach (var k in pp.Kernels)
                kernelInfoByName.TryAdd(k.Name, k);

            foreach (var contractKernel in contract.Kernels)
            {
                var report = EvaluateKernel(
                    contractKernel,
                    kernelInfoByName,
                    pp,
                    compileSource,
                    relShaderFile,
                    contractDir,
                    usc,
                    warp,
                    effectiveTier,
                    request.DumpDxbcDir);
                kernelReports.Add(report);
            }
        }

        var overallPass = globalErrors.Count == 0 &&
                          kernelReports.Count > 0 &&
                          kernelReports.All(k => k.Passed);
        return new ComputeVerificationReport(contract.Name, overallPass, sw.ElapsedMilliseconds, globalErrors, kernelReports);
    }

    private static ComputeKernelVerificationReport EvaluateKernel(
        ComputeContractKernel contractKernel,
        Dictionary<string, UscComputeKernelInfo> kernelInfoByName,
        UscPreprocessComputeResult pp,
        string compileSource,
        string relShaderFile,
        string contractDir,
        UnityShaderCompilerClient usc,
        ComputeWarpEvaluator warp,
        UscGraphicsTier effectiveTier,
        string? dumpDxbcDir)
    {
        var origCsDxbc = File.ReadAllBytes(ResolveContractRelativePath(contractKernel.CsDxbc, contractDir));
        var keywords = new List<string>(contractKernel.Keywords);

        var report = new ComputeKernelVerificationReport
        {
            Kernel = contractKernel.Name,
            Tag = contractKernel.Tag,
            Keywords = keywords,
            OrigCsDxbcBytes = origCsDxbc.Length,
        };

        if (!kernelInfoByName.TryGetValue(contractKernel.Name, out var kernelInfo))
        {
            report.Errors.Add($"Kernel '#pragma kernel {contractKernel.Name}' not found in candidate compute shader.");
            report.Passed = false;
            return report;
        }

        var requirements = pp.ResolveRequirements(keywords);
        var csRes = usc.CompileComputeKernel(
            compileSource,
            contractKernel.Name,
            keywords,
            fileName: relShaderFile,
            kernelMacros: kernelInfo.Macros,
            platform: UscPlatform.D3D11,
            buildPlatform: UscPlatform.D3D11,
            compileFlags: pp.CompileFlags,
            requirements: requirements,
            forceDxc: pp.ForceDxc,
            forceFxc: pp.ForceFxc,
            graphicsTier: effectiveTier);

        report.CsCompileOk = csRes.Ok && csRes.Dxbc.Length > 0;
        report.CsDxbcBytes = csRes.Dxbc.Length;
        if (!report.CsCompileOk)
        {
            report.Errors.Add("CS compile failed: " + string.Join("; ", csRes.Errors));
            report.Passed = false;
            return report;
        }

        DxbcStageInfo origCsInfo;
        DxbcStageInfo newCsInfo;
        CompiledStageBindings origCsB;
        CompiledStageBindings newCsB;
        try
        {
            origCsInfo = DxbcReflectionInspector.InspectStage(origCsDxbc);
            newCsInfo = DxbcReflectionInspector.InspectStage(csRes.Dxbc);
            origCsB = contractKernel.CsParams is not null
                ? BindingValidator.ToStageBindings(contractKernel.CsParams)
                : DxbcReflectionInspector.ExtractBindingsFromDxbc(origCsDxbc);
            newCsB = HasAnyBindings(csRes.Bindings)
                ? csRes.Bindings
                : DxbcReflectionInspector.ExtractBindingsFromDxbc(csRes.Dxbc);
        }
        catch (Exception ex)
        {
            report.Errors.Add($"REFLECT: {ex.Message}");
            report.Passed = false;
            return report;
        }

        if (!string.IsNullOrEmpty(dumpDxbcDir))
            StageArtifactDumper.DumpComputeArtifacts(dumpDxbcDir, contractKernel.Name, contractKernel.Tag, csRes.Dxbc, newCsB);

        report.ThreadGroupSizeOrig = [origCsInfo.ThreadGroupSize.X, origCsInfo.ThreadGroupSize.Y, origCsInfo.ThreadGroupSize.Z];
        report.ThreadGroupSizeNew = [newCsInfo.ThreadGroupSize.X, newCsInfo.ThreadGroupSize.Y, newCsInfo.ThreadGroupSize.Z];

        if (origCsInfo.ThreadGroupSize != newCsInfo.ThreadGroupSize)
        {
            report.Errors.Add(string.Format(
                CultureInfo.InvariantCulture,
                "ThreadGroupSize mismatch: expected ({0},{1},{2}), got ({3},{4},{5})",
                origCsInfo.ThreadGroupSize.X, origCsInfo.ThreadGroupSize.Y, origCsInfo.ThreadGroupSize.Z,
                newCsInfo.ThreadGroupSize.X, newCsInfo.ThreadGroupSize.Y, newCsInfo.ThreadGroupSize.Z));
        }

        var missingBindings = BindingValidator.CheckComputeBindingLiveness(origCsB, newCsB);
        report.MissingBindings = missingBindings;
        foreach (var mb in missingBindings)
            report.Errors.Add("BINDING: " + mb);

        ComputeWarpEvalResult eval;
        try
        {
            eval = warp.Evaluate(
                origCsDxbc, origCsB, origCsInfo,
                csRes.Dxbc, newCsB, newCsInfo,
                contractKernel.Dispatch);
        }
        catch (Exception ex)
        {
            eval = new ComputeWarpEvalResult { Ok = false, Error = ex.Message };
        }

        report.WarpOk = eval.Ok;
        report.UavDiffs = eval.UavDiffs;
        if (!eval.Ok)
        {
            var uavSummary = string.Join(
                "; ",
                eval.UavDiffs.Where(u => !u.Ok).Select(u => string.Format(
                    CultureInfo.InvariantCulture,
                    "{0}({1}): mae={2:G4}, maxErr={3:G4}, bitDiff={4}, nanDiff={5}{6}",
                    u.Name,
                    u.Kind,
                    u.Mae,
                    u.MaxAbsErr,
                    u.BitwiseMismatches,
                    u.NanMismatches,
                    u.WorstSample is not null ? $" | {u.WorstSample}" : string.Empty)));
            var msg = string.IsNullOrEmpty(uavSummary)
                ? $"Compute WARP failed: {eval.Error ?? "unknown error"}"
                : $"Compute WARP mismatch: {uavSummary}" + (eval.Error is not null ? $" ({eval.Error})" : string.Empty);
            report.Errors.Add(msg);
        }

        if (report.Errors.Count > 0)
        {
            var hints = BindingValidator.CollectBindingHints([("CS", origCsB, newCsB)]);
            if (hints.Count > 0)
                report.BindingHints = hints;
        }

        report.Passed = report.Errors.Count == 0;
        return report;
    }

    private static bool HasAnyBindings(CompiledStageBindings bindings) =>
        bindings.ConstantBuffers.Count > 0 ||
        bindings.Textures.Count > 0 ||
        bindings.Buffers.Count > 0 ||
        bindings.Uavs.Count > 0 ||
        bindings.Samplers.Count > 0;

    private static string ResolveContractRelativePath(string path, string contractDir) =>
        Path.IsPathRooted(path) || string.IsNullOrEmpty(contractDir)
            ? path
            : Path.GetFullPath(Path.Combine(contractDir, path));
}
