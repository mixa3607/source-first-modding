using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Sfm.Common.Models;
using Sfm.ShaderVerifier.Models;
using Sfm.ShaderVerifier.Validation;
using Sfm.ShaderVerifier.Validation.ShaderLab;
using Sfm.ShaderVerifier.Warp;
using Sfm.UnityShaderCompiler;

namespace Sfm.ShaderVerifier;

internal sealed record ShaderVerificationRequest(
    string UnityDir,
    string ContractPath,
    string ShaderPath,
    string? ProjectDir,
    string? ColorSpace,
    string? LightmapEncoding,
    string? DumpDxbcDir,
    int? GraphicsTier = null);

internal static class ShaderVerificationRunner
{
    private static readonly JsonSerializerOptions JsonReadOptions = new()
    {
        PropertyNameCaseInsensitive = true,
    };

    private static readonly Regex ShaderHeaderRegex = new(
        @"^\s*Shader\s+""([^""]+)""",
        RegexOptions.Multiline | RegexOptions.Compiled);

    public static ShaderVerificationReport Run(ShaderVerificationRequest request)
    {
        if (!string.IsNullOrEmpty(request.DumpDxbcDir))
            Directory.CreateDirectory(request.DumpDxbcDir);

        var sw = Stopwatch.StartNew();
        var fullContractPath = Path.GetFullPath(request.ContractPath);
        var contractDir = Path.GetDirectoryName(fullContractPath) ?? string.Empty;
        var contractJson = File.ReadAllText(fullContractPath, Encoding.UTF8);
        var contract = JsonSerializer.Deserialize<ShaderContractDocument>(contractJson, JsonReadOptions)
            ?? throw new InvalidDataException($"Failed to parse shader contract JSON: '{request.ContractPath}'.");

        var fullShaderPath = Path.GetFullPath(request.ShaderPath);
        var shaderSource = File.ReadAllText(fullShaderPath, Encoding.UTF8);
        var uncommentedSource = ShaderLabLexer.StripComments(shaderSource);

        var globalErrors = new List<string>();
        var variantReports = new List<VariantVerificationReport>();

        var nameMatch = ShaderHeaderRegex.Match(uncommentedSource);
        if (!nameMatch.Success || nameMatch.Groups[1].Value != contract.Name)
        {
            var actual = nameMatch.Success ? nameMatch.Groups[1].Value : "(none)";
            globalErrors.Add($"Shader name mismatch: expected '{contract.Name}', got '{actual}'");
        }

        var propertiesBlock = ShaderLabLexer.ExtractPropertiesBlock(uncommentedSource);
        var propHints = new Dictionary<string, ShaderContractProperty>(StringComparer.Ordinal);
        foreach (var p in contract.Properties)
        {
            propHints[p.Name] = p;
            if (propertiesBlock is null || !Regex.IsMatch(propertiesBlock, $@"\b{Regex.Escape(p.Name)}\s*\("))
                globalErrors.Add($"Missing Properties entry: '{p.Name}'");
        }

        var resolvedProjectRoot =
            (!string.IsNullOrEmpty(request.ProjectDir) && Directory.Exists(request.ProjectDir)
                ? Path.TrimEndingDirectorySeparator(Path.GetFullPath(request.ProjectDir))
                : null)
            ?? UnityProjectEnvironment.FindEnclosingUnityProject(fullShaderPath);
        var gammaColorSpace = UnityProjectEnvironment.ResolveGammaColorSpace(request.ColorSpace, resolvedProjectRoot);
        var resolvedLightmapEncoding =
            UnityProjectEnvironment.ResolveLightmapEncoding(request.LightmapEncoding, resolvedProjectRoot);
        var effectiveTier = ResolveGraphicsTier(request.GraphicsTier, contract, contractDir);

        using var usc = new UnityShaderCompilerClient(
            request.UnityDir,
            gammaColorSpace,
            resolvedLightmapEncoding,
            effectiveTier);
        using var warp = new WarpEvaluator();

        var (includeBaseDir, relShaderFile, includePaths) = ResolveIncludeLayout(fullShaderPath, resolvedProjectRoot, usc.CgIncludes);
        var packageRedirects = UnityProjectEnvironment.CollectPackageRedirects(resolvedProjectRoot, usc.DataDir);
        usc.InitializeCompiler(includePaths, packageRedirects);

        var pp = usc.Preprocess(shaderSource, includeBaseDir, relShaderFile);
        var hardPpErrs = pp.Errors
            .Where(e => e.Level >= 2)
            .Select(e => $"L{e.Line}: {e.Message}")
            .ToList();

        var normalPasses = contract.Passes.Where(p => p.Type == "Normal").ToList();
        var usePasses = contract.Passes
            .Where(p => p.Type == "UsePass" && !string.IsNullOrEmpty(p.UseName))
            .Select(p => p.UseName!)
            .ToList();

        foreach (var useName in usePasses)
        {
            if (!Regex.IsMatch(uncommentedSource, $@"\bUsePass\s+""{Regex.Escape(useName)}""", RegexOptions.IgnoreCase))
                globalErrors.Add($"Missing UsePass entry: '{useName}'");
        }

        var stateErrors = ShaderLabStateValidator.Validate(uncommentedSource, contract);
        globalErrors.AddRange(stateErrors);

        if (!pp.Ok || hardPpErrs.Count > 0)
        {
            globalErrors.Add("Preprocess failed: " + string.Join("; ", hardPpErrs));
        }
        else if (normalPasses.Count > 0)
        {
            if (pp.Snippets.Count < normalPasses.Count)
            {
                globalErrors.Add($"Expected at least {normalPasses.Count} compiled pass snippet(s), got {pp.Snippets.Count}");
            }
            else
            {
                for (var npIdx = 0; npIdx < normalPasses.Count; npIdx++)
                {
                    EvaluatePassVariants(
                        normalPasses[npIdx],
                        pp.Snippets[npIdx],
                        contractDir,
                        usc,
                        warp,
                        effectiveTier,
                        propHints,
                        includeBaseDir,
                        relShaderFile,
                        request.DumpDxbcDir,
                        variantReports);
                }
            }
        }

        var allVariantsPass = normalPasses.Count == 0
            ? usePasses.Count > 0
            : variantReports.Count > 0 && variantReports.All(v => v.Passed);
        var overallPass = globalErrors.Count == 0 && allVariantsPass;
        return new ShaderVerificationReport(contract.Name, overallPass, sw.ElapsedMilliseconds, globalErrors, variantReports);
    }

    internal static UscGraphicsTier ResolveGraphicsTier(
        int? explicitTier,
        ShaderContractDocument contract,
        string? contractDir = null)
    {
        var tierNum = explicitTier ?? contract.GraphicsTier;
        if (tierNum is not null)
        {
            return tierNum.Value switch
            {
                1 => UscGraphicsTier.Tier1,
                2 => UscGraphicsTier.Tier2,
                3 => UscGraphicsTier.Tier3,
                _ => throw new ArgumentOutOfRangeException(
                    nameof(explicitTier),
                    $"Invalid graphics tier {tierNum.Value}. Expected 1, 2, or 3."),
            };
        }

        if (!ContractUsesTier1Lookup(contract))
            return UscGraphicsTier.Tier3;

        // Shaders that explicitly call BRDF3_Unity_PBS (binding unity_NHxRoughness) while still compiled at
        // Tier3 have UNITY_ENABLE_REFLECTION_BUFFERS enabled, so their Deferred pass (4 color outputs) omits
        // unity_SpecCube0. Keep Tier3 in that case.
        if (ContractHasReflectionBufferDeferredPass(contract, contractDir))
            return UscGraphicsTier.Tier3;

        return UscGraphicsTier.Tier1;
    }

    internal static bool ContractHasReflectionBufferDeferredPass(
        ShaderContractDocument contract,
        string? contractDir = null)
    {
        foreach (var pass in contract.Passes)
        {
            var isDeferredTag = string.Equals(
                ResolveLightModeDefine(pass.Tags),
                "UNITY_PASS_DEFERRED",
                StringComparison.OrdinalIgnoreCase);

            foreach (var variant in pass.Variants ?? [])
            {
                var isDeferred = isDeferredTag ||
                                 variant.Keywords.Any(k => k.Equals("UNITY_PASS_DEFERRED", StringComparison.OrdinalIgnoreCase));

                if (!isDeferred && !string.IsNullOrWhiteSpace(variant.PsDxbc))
                {
                    var psPath = ResolveContractRelativePath(variant.PsDxbc, contractDir ?? string.Empty);
                    if (File.Exists(psPath))
                    {
                        try
                        {
                            var origPsInfo = DxbcReflectionInspector.InspectStage(File.ReadAllBytes(psPath));
                            isDeferred = DxbcReflectionInspector.CountPixelTargets(origPsInfo.Outputs) == 4;
                        }
                        catch
                        {
                            // Ignore malformed/synthetic paths in unit tests.
                        }
                    }
                }

                if (!isDeferred)
                    continue;

                var bindsSpecCube0 = variant.PsParams?.Textures is not null &&
                                     variant.PsParams.Textures.Any(t =>
                                         t.Name.Equals("unity_SpecCube0", StringComparison.OrdinalIgnoreCase));
                if (!bindsSpecCube0)
                    return true;
            }
        }

        return false;
    }

    internal static bool ContractUsesTier1Lookup(ShaderContractDocument contract)
    {
        foreach (var pass in contract.Passes)
        {
            foreach (var variant in pass.Variants ?? [])
            {
                ShaderStageParams?[] stages =
                [
                    variant.VsParams,
                    variant.PsParams,
                    variant.GsParams,
                    variant.HsParams,
                    variant.DsParams,
                ];

                foreach (var stage in stages)
                {
                    if (stage?.Textures is null)
                        continue;

                    foreach (var tex in stage.Textures)
                    {
                        if (tex.Name.Equals("unity_NHxRoughness", StringComparison.OrdinalIgnoreCase))
                            return true;
                    }
                }
            }
        }

        return false;
    }

    internal static (string IncludeBaseDir, string RelShaderFile, List<string> IncludePaths) ResolveIncludeLayout(
        string fullShaderPath,
        string? projectRoot,
        string cgIncludes)
    {
        var shaderDir = Path.GetDirectoryName(fullShaderPath) ?? cgIncludes;
        string includeBaseDir;
        string relShaderFile;
        var normProjectRoot = projectRoot is not null ? Path.TrimEndingDirectorySeparator(projectRoot) : null;
        if (normProjectRoot is not null &&
            fullShaderPath.StartsWith(normProjectRoot + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
        {
            includeBaseDir = normProjectRoot;
            relShaderFile = fullShaderPath[(normProjectRoot.Length + 1)..];
        }
        else
        {
            includeBaseDir = shaderDir;
            relShaderFile = Path.GetFileName(fullShaderPath);
        }

        var includePaths = new List<string> { cgIncludes.Replace('\\', '/') };
        var normShaderDir = shaderDir.Replace('\\', '/');
        if (!includePaths.Contains(normShaderDir))
            includePaths.Add(normShaderDir);

        return (includeBaseDir, relShaderFile, includePaths);
    }

    private static void EvaluatePassVariants(
        ShaderContractPass pass,
        UscSnippet snippet,
        string contractDir,
        UnityShaderCompilerClient usc,
        WarpEvaluator warp,
        UscGraphicsTier effectiveTier,
        Dictionary<string, ShaderContractProperty> propHints,
        string includeBaseDir,
        string relShaderFile,
        string? dumpDxbcDir,
        List<VariantVerificationReport> variantReports)
    {
        var passLightModeDefine = ResolveLightModeDefine(pass.Tags);
        foreach (var variant in pass.Variants ?? [])
        {
            var keywords = new List<string>(variant.Keywords);
            if (passLightModeDefine is not null && !keywords.Contains(passLightModeDefine))
                keywords.Add(passLightModeDefine);

            var origVsDxbc = File.ReadAllBytes(ResolveContractRelativePath(variant.VsDxbc, contractDir));
            var origPsDxbc = File.ReadAllBytes(ResolveContractRelativePath(variant.PsDxbc, contractDir));
            var origHsDxbc = !string.IsNullOrWhiteSpace(variant.HsDxbc)
                ? File.ReadAllBytes(ResolveContractRelativePath(variant.HsDxbc, contractDir))
                : null;
            var origDsDxbc = !string.IsNullOrWhiteSpace(variant.DsDxbc)
                ? File.ReadAllBytes(ResolveContractRelativePath(variant.DsDxbc, contractDir))
                : null;
            var origGsDxbc = !string.IsNullOrWhiteSpace(variant.GsDxbc)
                ? File.ReadAllBytes(ResolveContractRelativePath(variant.GsDxbc, contractDir))
                : null;

            var vsRes = usc.CompileSnippet(snippet, UscShaderStage.Vertex, keywords, includeBaseDir, relShaderFile, graphicsTier: effectiveTier);
            var psRes = usc.CompileSnippet(snippet, UscShaderStage.Fragment, keywords, includeBaseDir, relShaderFile, graphicsTier: effectiveTier);
            var hsRes = origHsDxbc is { Length: > 0 }
                ? usc.CompileSnippet(snippet, UscShaderStage.Hull, keywords, includeBaseDir, relShaderFile, graphicsTier: effectiveTier)
                : null;
            var dsRes = origDsDxbc is { Length: > 0 }
                ? usc.CompileSnippet(snippet, UscShaderStage.Domain, keywords, includeBaseDir, relShaderFile, graphicsTier: effectiveTier)
                : null;
            var gsRes = origGsDxbc is { Length: > 0 }
                ? usc.CompileSnippet(snippet, UscShaderStage.Geometry, keywords, includeBaseDir, relShaderFile, graphicsTier: effectiveTier)
                : null;

            if (!string.IsNullOrEmpty(dumpDxbcDir))
            {
                StageArtifactDumper.DumpStageArtifacts(dumpDxbcDir, pass.Index, "vs", variant.Tag, vsRes);
                StageArtifactDumper.DumpStageArtifacts(dumpDxbcDir, pass.Index, "ps", variant.Tag, psRes);
                if (hsRes is not null)
                    StageArtifactDumper.DumpStageArtifacts(dumpDxbcDir, pass.Index, "hs", variant.Tag, hsRes);
                if (dsRes is not null)
                    StageArtifactDumper.DumpStageArtifacts(dumpDxbcDir, pass.Index, "ds", variant.Tag, dsRes);
                if (gsRes is not null)
                    StageArtifactDumper.DumpStageArtifacts(dumpDxbcDir, pass.Index, "gs", variant.Tag, gsRes);
            }

            var report = new VariantVerificationReport
            {
                Pass = pass.Index,
                Tag = variant.Tag,
                Keywords = keywords,
                VsCompileOk = vsRes.Ok && vsRes.Dxbc.Length > 0,
                PsCompileOk = psRes.Ok && psRes.Dxbc.Length > 0,
                VsDxbcBytes = vsRes.Dxbc.Length,
                PsDxbcBytes = psRes.Dxbc.Length,
                OrigVsDxbcBytes = origVsDxbc.Length,
                OrigPsDxbcBytes = origPsDxbc.Length,
                HsCompileOk = hsRes is not null ? hsRes.Ok && hsRes.Dxbc.Length > 0 : null,
                HsDxbcBytes = hsRes?.Dxbc.Length,
                OrigHsDxbcBytes = origHsDxbc?.Length,
                DsCompileOk = dsRes is not null ? dsRes.Ok && dsRes.Dxbc.Length > 0 : null,
                DsDxbcBytes = dsRes?.Dxbc.Length,
                OrigDsDxbcBytes = origDsDxbc?.Length,
                GsCompileOk = gsRes is not null ? gsRes.Ok && gsRes.Dxbc.Length > 0 : null,
                GsDxbcBytes = gsRes?.Dxbc.Length,
                OrigGsDxbcBytes = origGsDxbc?.Length,
            };

            if (!report.VsCompileOk)
                report.Errors.Add("VS compile failed: " + string.Join("; ", vsRes.Errors));
            if (!report.PsCompileOk)
                report.Errors.Add("PS compile failed: " + string.Join("; ", psRes.Errors));
            if (hsRes is not null && report.HsCompileOk == false)
                report.Errors.Add("HS compile failed: " + string.Join("; ", hsRes.Errors));
            if (dsRes is not null && report.DsCompileOk == false)
                report.Errors.Add("DS compile failed: " + string.Join("; ", dsRes.Errors));
            if (gsRes is not null && report.GsCompileOk == false)
                report.Errors.Add("GS compile failed: " + string.Join("; ", gsRes.Errors));

            if (report.Errors.Count == 0)
            {
                var origVsB = BindingValidator.ToStageBindings(variant.VsParams);
                var origPsB = BindingValidator.ToStageBindings(variant.PsParams);
                var origHsB = hsRes is not null ? BindingValidator.ToStageBindings(variant.HsParams) : null;
                var origDsB = dsRes is not null ? BindingValidator.ToStageBindings(variant.DsParams) : null;
                var origGsB = gsRes is not null ? BindingValidator.ToStageBindings(variant.GsParams) : null;

                var activeBindingPairs = new List<(string Stage, CompiledStageBindings Orig, CompiledStageBindings New)>
                {
                    ("VS", origVsB, vsRes.Bindings),
                };
                if (origHsB is not null && hsRes is not null)
                    activeBindingPairs.Add(("HS", origHsB, hsRes.Bindings));
                if (origDsB is not null && dsRes is not null)
                    activeBindingPairs.Add(("DS", origDsB, dsRes.Bindings));
                if (origGsB is not null && gsRes is not null)
                    activeBindingPairs.Add(("GS", origGsB, gsRes.Bindings));
                activeBindingPairs.Add(("PS", origPsB, psRes.Bindings));

                DxbcStageInfo? newVsInfo = null;
                DxbcStageInfo? newHsInfo = null;
                DxbcStageInfo? newDsInfo = null;
                DxbcStageInfo? newGsInfo = null;
                DxbcStageInfo? newPsInfo = null;
                try
                {
                    newVsInfo = DxbcReflectionInspector.InspectStage(vsRes.Dxbc);
                    if (hsRes is not null)
                        newHsInfo = DxbcReflectionInspector.InspectStage(hsRes.Dxbc);
                    if (dsRes is not null)
                        newDsInfo = DxbcReflectionInspector.InspectStage(dsRes.Dxbc);
                    if (gsRes is not null)
                        newGsInfo = DxbcReflectionInspector.InspectStage(gsRes.Dxbc);
                    newPsInfo = DxbcReflectionInspector.InspectStage(psRes.Dxbc);
                }
                catch (Exception ex)
                {
                    report.Errors.Add($"REFLECT: {ex.Message}");
                }

                if (newVsInfo is not null && newPsInfo is not null)
                {
                    var linkIssues = ValidatePipelineLinkage(newVsInfo, newHsInfo, newDsInfo, newGsInfo, newPsInfo);
                    report.LinkageIssues = linkIssues;
                    foreach (var li in linkIssues)
                        report.Errors.Add("LINKAGE: " + li);

                    var missingBindings = BindingValidator.CheckMaterialBindingLiveness(activeBindingPairs, propHints);
                    report.MissingBindings = missingBindings;
                    foreach (var mb in missingBindings)
                        report.Errors.Add("BINDING: " + mb);

                    WarpEvalResult eval;
                    try
                    {
                        var origVsInfo = DxbcReflectionInspector.InspectStage(origVsDxbc);
                        var origPsInfo = DxbcReflectionInspector.InspectStage(origPsDxbc);
                        var origHsSlice = origHsDxbc is { Length: > 0 } && origHsB is not null
                            ? new StageSlice(origHsDxbc, origHsB, DxbcReflectionInspector.InspectStage(origHsDxbc))
                            : (StageSlice?)null;
                        var origDsSlice = origDsDxbc is { Length: > 0 } && origDsB is not null
                            ? new StageSlice(origDsDxbc, origDsB, DxbcReflectionInspector.InspectStage(origDsDxbc))
                            : (StageSlice?)null;
                        var origGsSlice = origGsDxbc is { Length: > 0 } && origGsB is not null
                            ? new StageSlice(origGsDxbc, origGsB, DxbcReflectionInspector.InspectStage(origGsDxbc))
                            : (StageSlice?)null;

                        var newHsSlice = hsRes is not null && newHsInfo is not null
                            ? new StageSlice(hsRes.Dxbc, hsRes.Bindings, newHsInfo)
                            : (StageSlice?)null;
                        var newDsSlice = dsRes is not null && newDsInfo is not null
                            ? new StageSlice(dsRes.Dxbc, dsRes.Bindings, newDsInfo)
                            : (StageSlice?)null;
                        var newGsSlice = gsRes is not null && newGsInfo is not null
                            ? new StageSlice(gsRes.Dxbc, gsRes.Bindings, newGsInfo)
                            : (StageSlice?)null;

                        eval = warp.Evaluate(
                            new GraphicsPipelineInput(
                                new StageSlice(origVsDxbc, origVsB, origVsInfo),
                                new StageSlice(origPsDxbc, origPsB, origPsInfo),
                                origHsSlice,
                                origDsSlice,
                                origGsSlice),
                            new GraphicsPipelineInput(
                                new StageSlice(vsRes.Dxbc, vsRes.Bindings, newVsInfo),
                                new StageSlice(psRes.Dxbc, psRes.Bindings, newPsInfo),
                                newHsSlice,
                                newDsSlice,
                                newGsSlice),
                            propHints);
                    }
                    catch (Exception ex)
                    {
                        eval = new WarpEvalResult { Ok = false, Error = ex.Message };
                    }

                    PopulateWarpMetrics(report, eval);
                }

                if (report.Errors.Count > 0)
                {
                    var hints = BindingValidator.CollectBindingHints(activeBindingPairs);
                    if (hints.Count > 0)
                        report.BindingHints = hints;
                }
            }

            report.Passed = report.Errors.Count == 0;
            variantReports.Add(report);
        }
    }

    internal static List<string> ValidatePipelineLinkage(
        DxbcStageInfo vsInfo,
        DxbcStageInfo? hsInfo,
        DxbcStageInfo? dsInfo,
        DxbcStageInfo? gsInfo,
        DxbcStageInfo psInfo)
    {
        var chain = new List<(string Name, DxbcStageInfo Info)> { ("VS", vsInfo) };
        if (hsInfo is not null)
            chain.Add(("HS", hsInfo));
        if (dsInfo is not null)
            chain.Add(("DS", dsInfo));
        if (gsInfo is not null)
            chain.Add(("GS", gsInfo));
        chain.Add(("PS", psInfo));

        var issues = new List<string>();
        for (var i = 0; i + 1 < chain.Count; i++)
        {
            var prod = chain[i];
            var cons = chain[i + 1];
            issues.AddRange(DxbcReflectionInspector.CheckStageLinkage(
                prod.Name, prod.Info.Outputs, cons.Name, cons.Info.Inputs));

            if (prod.Name == "HS" && cons.Name == "DS")
            {
                issues.AddRange(DxbcReflectionInspector.CheckStageLinkage(
                    "HS(patch)", prod.Info.PatchConstants, "DS(patch)", cons.Info.PatchConstants));
            }
        }

        return issues;
    }

    private static string ResolveContractRelativePath(string path, string contractDir) =>
        Path.IsPathRooted(path) || string.IsNullOrEmpty(contractDir)
            ? path
            : Path.GetFullPath(Path.Combine(contractDir, path));

    private static void PopulateWarpMetrics(VariantVerificationReport report, WarpEvalResult eval)
    {
        report.WarpOk = eval.Ok;
        report.WarpTargetCount = eval.TargetCount;
        report.WarpMae = Math.Round(eval.Mae, 7);
        report.WarpChannelMae =
        [
            Math.Round(eval.ChannelMae[0], 6),
            Math.Round(eval.ChannelMae[1], 6),
            Math.Round(eval.ChannelMae[2], 6),
            Math.Round(eval.ChannelMae[3], 6),
        ];
        report.WarpDepthMae = Math.Round(eval.DepthMae, 7);
        report.WarpMaxAbsErr = Math.Round(eval.MaxAbsErr, 7);
        report.WarpMatchRatio1e3 = Math.Round(eval.MatchRatio1e3, 5);
        report.WarpDiscardMismatches = eval.DiscardMismatches;
        report.WarpNanMismatches = eval.NanMismatches;
        report.WarpActivePixelsOrig = eval.ActivePixelsOrig;
        report.WarpActivePixelsNew = eval.ActivePixelsNew;
        report.WarpWorstSample = eval.WorstSample;
        report.WarpProbeMode = eval.ProbeMode;
        report.WarpPsInvocationsOrig = eval.PsInvocationsOrig;
        report.WarpPsInvocationsNew = eval.PsInvocationsNew;
        report.WarpUavDiffs = eval.UavDiffs;

        if (!eval.Ok)
        {
            var msg = string.Format(
                CultureInfo.InvariantCulture,
                "WARP mismatch (RTs={0}, mode={1}): mae={2:G4} [R={3:G4}, G={4:G4}, B={5:G4}, A={6:G4}], depthMae={7:G4}, maxErr={8:G4}, match1e3={9:P2}, discardDiff={10}, nanDiff={11}",
                eval.TargetCount, eval.ProbeMode, eval.Mae,
                eval.ChannelMae[0], eval.ChannelMae[1], eval.ChannelMae[2], eval.ChannelMae[3],
                eval.DepthMae, eval.MaxAbsErr, eval.MatchRatio1e3,
                eval.DiscardMismatches, eval.NanMismatches);
            if (eval.WorstSample is not null)
                msg += " | worst: " + eval.WorstSample;
            if (eval.Error is not null)
                msg += " (" + eval.Error + ")";
            report.Errors.Add(msg);
        }
    }

    private static string? ResolveLightModeDefine(Dictionary<string, string>? tags)
    {
        if (tags is null)
            return null;

        foreach (var kv in tags)
        {
            if (kv.Key.Equals("LIGHTMODE", StringComparison.OrdinalIgnoreCase) && kv.Value.Length > 0)
                return "UNITY_PASS_" + kv.Value.ToUpperInvariant();
        }

        return null;
    }
}
