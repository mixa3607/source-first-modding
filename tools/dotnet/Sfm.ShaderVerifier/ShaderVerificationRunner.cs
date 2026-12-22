using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Sfm.Common.Models;
using Sfm.ShaderVerifier.Models;
using Sfm.ShaderVerifier.Validation;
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
    string? DumpDxbcDir);

internal static class ShaderVerificationRunner
{
    private static readonly JsonSerializerOptions JsonReadOptions = new()
    {
        PropertyNameCaseInsensitive = true,
    };

    private static readonly Regex CommentsRegex = new(
        @"""(?:\\.|[^""\\])*""|//[^\r\n]*|/\*[\s\S]*?\*/",
        RegexOptions.Compiled);

    private static readonly Regex ShaderHeaderRegex = new(
        @"^\s*Shader\s+""([^""]+)""",
        RegexOptions.Multiline | RegexOptions.Compiled);

    private static readonly Regex PropertiesHeaderRegex = new(
        @"\bProperties\s*\{",
        RegexOptions.Compiled);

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
        var uncommentedSource = StripComments(shaderSource);

        var globalErrors = new List<string>();
        var variantReports = new List<VariantVerificationReport>();

        var nameMatch = ShaderHeaderRegex.Match(uncommentedSource);
        if (!nameMatch.Success || nameMatch.Groups[1].Value != contract.Name)
        {
            var actual = nameMatch.Success ? nameMatch.Groups[1].Value : "(none)";
            globalErrors.Add($"Shader name mismatch: expected '{contract.Name}', got '{actual}'");
        }

        var propertiesBlock = ExtractPropertiesBlock(uncommentedSource);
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

        using var usc = new UnityShaderCompilerClient(request.UnityDir, gammaColorSpace, resolvedLightmapEncoding);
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

    internal static string StripComments(string source) =>
        CommentsRegex.Replace(source, match => match.Value[0] == '"' ? match.Value : string.Empty);

    internal static string? ExtractPropertiesBlock(string uncommentedSource)
    {
        var match = PropertiesHeaderRegex.Match(uncommentedSource);
        if (!match.Success)
            return null;

        var start = match.Index + match.Length;
        var depth = 1;
        var inString = false;
        for (var i = start; i < uncommentedSource.Length; i++)
        {
            var c = uncommentedSource[i];
            if (inString)
            {
                if (c == '\\' && i + 1 < uncommentedSource.Length)
                    i++;
                else if (c == '"')
                    inString = false;
                continue;
            }

            if (c == '"')
            {
                inString = true;
            }
            else if (c == '{')
            {
                depth++;
            }
            else if (c == '}')
            {
                depth--;
                if (depth == 0)
                    return uncommentedSource[start..i];
            }
        }

        return null;
    }

    private static void EvaluatePassVariants(
        ShaderContractPass pass,
        UscSnippet snippet,
        string contractDir,
        UnityShaderCompilerClient usc,
        WarpEvaluator warp,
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

            var vsRes = usc.CompileSnippet(snippet.Text, UscShaderStage.Vertex, keywords, includeBaseDir, relShaderFile);
            var psRes = usc.CompileSnippet(snippet.Text, UscShaderStage.Fragment, keywords, includeBaseDir, relShaderFile);

            if (!string.IsNullOrEmpty(dumpDxbcDir))
            {
                StageArtifactDumper.DumpStageArtifacts(dumpDxbcDir, pass.Index, "vs", variant.Tag, vsRes);
                StageArtifactDumper.DumpStageArtifacts(dumpDxbcDir, pass.Index, "ps", variant.Tag, psRes);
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
            };

            if (!report.VsCompileOk)
                report.Errors.Add("VS compile failed: " + string.Join("; ", vsRes.Errors));
            if (!report.PsCompileOk)
                report.Errors.Add("PS compile failed: " + string.Join("; ", psRes.Errors));

            if (report.Errors.Count == 0)
            {
                var origVsB = BindingValidator.ToStageBindings(variant.VsParams);
                var origPsB = BindingValidator.ToStageBindings(variant.PsParams);

                DxbcStageInfo? newVsInfo = null;
                DxbcStageInfo? newPsInfo = null;
                try
                {
                    newVsInfo = DxbcReflectionInspector.InspectStage(vsRes.Dxbc);
                    newPsInfo = DxbcReflectionInspector.InspectStage(psRes.Dxbc);
                }
                catch (Exception ex)
                {
                    report.Errors.Add($"REFLECT: {ex.Message}");
                }

                if (newVsInfo is not null && newPsInfo is not null)
                {
                    var linkIssues = DxbcReflectionInspector.CheckVsPsLinkage(newVsInfo.Outputs, newPsInfo.Inputs);
                    report.LinkageIssues = linkIssues;
                    foreach (var li in linkIssues)
                        report.Errors.Add("LINKAGE: " + li);

                    var missingBindings = BindingValidator.CheckMaterialBindingLiveness(
                        origVsB, origPsB, vsRes.Bindings, psRes.Bindings, propHints);
                    report.MissingBindings = missingBindings;
                    foreach (var mb in missingBindings)
                        report.Errors.Add("BINDING: " + mb);

                    WarpEvalResult eval;
                    try
                    {
                        var origVsInfo = DxbcReflectionInspector.InspectStage(origVsDxbc);
                        var origPsInfo = DxbcReflectionInspector.InspectStage(origPsDxbc);
                        eval = warp.Evaluate(
                            origVsDxbc, origVsB, origVsInfo,
                            origPsDxbc, origPsB, origPsInfo,
                            vsRes.Dxbc, vsRes.Bindings, newVsInfo,
                            psRes.Dxbc, psRes.Bindings, newPsInfo,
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
                    var hints = BindingValidator.CollectBindingHints(origVsB, vsRes.Bindings, origPsB, psRes.Bindings);
                    if (hints.Count > 0)
                        report.BindingHints = hints;
                }
            }

            report.Passed = report.Errors.Count == 0;
            variantReports.Add(report);
        }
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

        if (!eval.Ok)
        {
            var msg = string.Format(
                CultureInfo.InvariantCulture,
                "WARP mismatch (RTs={0}): mae={1:G4} [R={2:G4}, G={3:G4}, B={4:G4}, A={5:G4}], depthMae={6:G4}, maxErr={7:G4}, match1e3={8:P2}, discardDiff={9}, nanDiff={10}",
                eval.TargetCount, eval.Mae,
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

    private static (string IncludeBaseDir, string RelShaderFile, List<string> IncludePaths) ResolveIncludeLayout(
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
