using System.Collections.ObjectModel;
using Sfm.Common.Models;
using Sfm.Common.Services;
using Sfm.Common.Services.Config;
using Sfm.UnityShaderCompiler;

namespace Sfm.ShaderVerifier.Tests;

internal sealed record CorpusCaseResult(
    string CaseId,
    bool Passed,
    IReadOnlyList<string> Errors);

internal sealed record CorpusNegativeResult(
    string CaseId,
    bool CaughtAsExpected,
    IReadOnlyList<string> Errors);

internal sealed record UnityVersionCorpusResult(
    string UnityVersion,
    string ProtocolName,
    IReadOnlyList<CorpusCaseResult> Positives,
    IReadOnlyList<CorpusNegativeResult> Negatives);

internal static class UnityCorpusHarness
{
    private static readonly string[] DefaultHubDirs =
    [
        @"C:\Program Files\Unity\Hub\Editor",
        @"D:\Program Files\Unity\Hub\Editor",
    ];

    private static readonly GraphicsCaseSpec[] GraphicsCases =
    [
        new("01_UnlitBasic", "01_UnlitBasic.shader", UscGraphicsTier.Tier3),
        new("02_SurfaceStandard_Tier3", "02_SurfaceStandard_Tier3.shader", UscGraphicsTier.Tier3),
        new("03_SurfaceStandard_Tier1_BRDF3", "03_SurfaceStandard_Tier1_BRDF3.shader", UscGraphicsTier.Tier1),
        new("04_HlslProgram_SM50_GatherSample", "04_HlslProgram_SM50_GatherSample.shader", UscGraphicsTier.Tier3),
        new("05_Texture3D_Cube_CubeArray_Cmp", "05_Texture3D_Cube_CubeArray_Cmp.shader", UscGraphicsTier.Tier3),
        new("06_Texture2DMS_Load", "06_Texture2DMS_Load.shader", UscGraphicsTier.Tier3),
        new("07_StructuredBuffer_Instanced_Matrix_Depth", "07_StructuredBuffer_Instanced_Matrix_Depth.shader", UscGraphicsTier.Tier3),
        new("08_ByteAddress_TypedBuffer", "08_ByteAddress_TypedBuffer.shader", UscGraphicsTier.Tier3),
        new("09_PixelShaderUav", "09_PixelShaderUav.shader", UscGraphicsTier.Tier3),
        new("10_VertexId_MRT_RTArray", "10_VertexId_MRT_RTArray.shader", UscGraphicsTier.Tier3),
        new("11_ClipNegative_And_AllDiscard", "11_ClipNegative_And_AllDiscard.shader", UscGraphicsTier.Tier3),
        new("12_GeometryShader", "12_GeometryShader.shader", UscGraphicsTier.Tier3),
        new("13_Tessellation_HS_DS", "13_Tessellation_HS_DS.shader", UscGraphicsTier.Tier3),
    ];

    private static readonly ComputeCaseSpec[] ComputeCases =
    [
        new("C01_RWTexture2D_Filter", "C01_RWTexture2D_Filter.compute"),
        new("C02_RWTexture3D_Array", "C02_RWTexture3D_Array.compute"),
        new("C03_RWStructuredBuffer_Struct", "C03_RWStructuredBuffer_Struct.compute"),
        new("C04_Groupshared_InterlockedAdd_Clear", "C04_Groupshared_InterlockedAdd_Clear.compute"),
        new("C05_AppendConsume_ByteAddress", "C05_AppendConsume_ByteAddress.compute"),
        new("C06_MultiCompile_Keywords", "C06_MultiCompile_Keywords.compute"),
    ];

    private static readonly NegativeCaseSpec[] NegativeCases =
    [
        new("NEG01_MathBug", "NEG01_MathBug.shader", IsCompute: false, BaseCaseId: "01_UnlitBasic"),
        new("NEG02_BrokenVS", "NEG02_BrokenVS.shader", IsCompute: false, BaseCaseId: "11_ClipNegative_And_AllDiscard"),
        new("NEG03_WrongNumthreads", "NEG03_WrongNumthreads.compute", IsCompute: true, BaseCaseId: "C01_RWTexture2D_Filter"),
        new("NEG04_ComputeMathBug", "NEG04_ComputeMathBug.compute", IsCompute: true, BaseCaseId: "C04_Groupshared_InterlockedAdd_Clear"),
    ];

    public static int PositiveCaseCount => GraphicsCases.Length + ComputeCases.Length;

    public static int NegativeCaseCount => NegativeCases.Length;

    public static string? TryResolveDefaultUnityDir()
    {
        try
        {
            var cfgService = new RepoConfigService(new RepoManager());
            var root = cfgService.FindRepoRoot(AppContext.BaseDirectory);
            var cfg = cfgService.Load(root);
            if (!cfg.TryBind<string>("unityProject.unityExe", out var unityExe) || string.IsNullOrWhiteSpace(unityExe))
                return null;

            var normalizedExe = NormalizeHostPath(unityExe.Trim());
            var editorDir = Path.GetDirectoryName(normalizedExe);
            var candidate = string.IsNullOrEmpty(editorDir) ? normalizedExe : Path.GetDirectoryName(editorDir);
            if (string.IsNullOrEmpty(candidate))
                return null;

            var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(candidate));
            return HasUnityShaderCompiler(full) ? full : null;
        }
        catch (ConfigUsageException)
        {
            return null;
        }
    }

    public static IReadOnlyList<string> DiscoverInstalledUnityDirs()
    {
        var comparer = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
        var discovered = new HashSet<string>(comparer);

        var hubRoots = new List<string>();
        var envHubDirs = Environment.GetEnvironmentVariable("SFM_UNITY_HUB_DIRS");
        if (!string.IsNullOrWhiteSpace(envHubDirs))
        {
            var separators = Path.PathSeparator == ';'
                ? new[] { ';' }
                : new[] { Path.PathSeparator, ';' };
            foreach (var entry in envHubDirs.Split(separators, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                hubRoots.Add(NormalizeHostPath(entry));
        }

        hubRoots.AddRange(DefaultHubDirs);

        foreach (var hubRoot in hubRoots)
        {
            if (!Directory.Exists(hubRoot))
                continue;

            foreach (var child in Directory.EnumerateDirectories(hubRoot))
            {
                var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(child));
                if (HasUnityShaderCompiler(full))
                    discovered.Add(full);
            }
        }

        var defaultDir = TryResolveDefaultUnityDir();
        if (defaultDir is not null)
            discovered.Add(defaultDir);

        return discovered
            .OrderBy(Path.GetFileName, StringComparer.OrdinalIgnoreCase)
            .ThenBy(d => d, comparer)
            .ToList();
    }

    public static UnityVersionCorpusResult RunVersionSuite(string unityDir, bool runNegatives)
    {
        var versionLabel = Path.GetFileName(Path.TrimEndingDirectorySeparator(unityDir));
        var tempRoot = Directory.CreateTempSubdirectory($"sfm-corpus-{versionLabel}-").FullName;

        try
        {
            var stagedCorpusDir = Path.Combine(tempRoot, "corpus");
            StageCorpusFixtures(stagedCorpusDir);

            var shadersDir = Path.Combine(stagedCorpusDir, "shaders");
            var computesDir = Path.Combine(stagedCorpusDir, "computes");
            var negativesDir = Path.Combine(stagedCorpusDir, "negatives");

            string protocolName;
            var contractsByCase = new Dictionary<string, string>(StringComparer.Ordinal);
            var positives = new List<CorpusCaseResult>(PositiveCaseCount);

            using (var uscTier3 = new UnityShaderCompilerClient(unityDir))
            using (var uscTier1 = new UnityShaderCompilerClient(unityDir, graphicsTier: UscGraphicsTier.Tier1))
            {
                protocolName = uscTier3.ProtocolName;
                string[] includePaths =
                [
                    uscTier3.CgIncludes.Replace('\\', '/'),
                    shadersDir.Replace('\\', '/'),
                    computesDir.Replace('\\', '/'),
                ];
                var emptyRedirects = ReadOnlyDictionary<string, string>.Empty;
                uscTier3.InitializeCompiler(includePaths, emptyRedirects);
                uscTier1.InitializeCompiler(includePaths, emptyRedirects);

                foreach (var spec in GraphicsCases)
                {
                    var shaderPath = Path.Combine(shadersDir, spec.FileName);
                    var caseDir = Path.Combine(tempRoot, spec.Id);
                    Directory.CreateDirectory(caseDir);
                    var usc = spec.GraphicsTier == UscGraphicsTier.Tier1 ? uscTier1 : uscTier3;

                    var result = RunGraphicsCase(unityDir, spec, shaderPath, caseDir, usc, out var contractPath);
                    if (contractPath is not null)
                        contractsByCase[spec.Id] = contractPath;
                    positives.Add(result);
                }

                foreach (var spec in ComputeCases)
                {
                    var computePath = Path.Combine(computesDir, spec.FileName);
                    var caseDir = Path.Combine(tempRoot, spec.Id);
                    Directory.CreateDirectory(caseDir);

                    var result = RunComputeCase(unityDir, spec, computePath, caseDir, uscTier3, out var contractPath);
                    if (contractPath is not null)
                        contractsByCase[spec.Id] = contractPath;
                    positives.Add(result);
                }
            }

            var negatives = new List<CorpusNegativeResult>();
            if (runNegatives)
            {
                foreach (var neg in NegativeCases)
                {
                    var negPath = Path.Combine(negativesDir, neg.FileName);
                    if (!contractsByCase.TryGetValue(neg.BaseCaseId, out var baseContractPath))
                    {
                        negatives.Add(new CorpusNegativeResult(
                            neg.Id,
                            CaughtAsExpected: false,
                            Errors: [$"Base contract '{neg.BaseCaseId}' was not produced."]));
                        continue;
                    }

                    negatives.Add(RunNegativeCase(unityDir, neg, negPath, baseContractPath));
                }
            }

            return new UnityVersionCorpusResult(versionLabel, protocolName, positives, negatives);
        }
        finally
        {
            if (Directory.Exists(tempRoot))
                Directory.Delete(tempRoot, recursive: true);
        }
    }

    private static CorpusCaseResult RunGraphicsCase(
        string unityDir,
        GraphicsCaseSpec spec,
        string shaderPath,
        string caseDir,
        UnityShaderCompilerClient usc,
        out string? contractPath)
    {
        var built = UnityCorpusContractBuilder.BuildGraphicsContract(spec.Id, spec.GraphicsTier, shaderPath, caseDir, usc);
        contractPath = built.ContractPath;
        if (built.ContractPath is null)
            return new CorpusCaseResult(spec.Id, Passed: false, built.Errors);

        var report = ShaderVerificationRunner.Run(new ShaderVerificationRequest(
            UnityDir: unityDir,
            ContractPath: built.ContractPath,
            ShaderPath: shaderPath,
            ProjectDir: null,
            ColorSpace: null,
            LightmapEncoding: null,
            DumpDxbcDir: null));

        var errors = new List<string>(report.GlobalErrors);
        foreach (var v in report.Variants)
        {
            foreach (var err in v.Errors)
                errors.Add($"p{v.Pass}/{v.Tag}: {err}");
        }

        ValidateGraphicsFeatureInvariants(spec.Id, built.BoundNHxRoughness, report, errors);
        return new CorpusCaseResult(spec.Id, report.Passed && errors.Count == 0, errors);
    }

    private static void ValidateGraphicsFeatureInvariants(
        string caseId,
        bool boundNHxRoughness,
        ShaderVerificationReport report,
        List<string> errors)
    {
        if (caseId == "03_SurfaceStandard_Tier1_BRDF3" && !boundNHxRoughness)
            errors.Add("Expected unity_NHxRoughness binding in Tier1 BRDF3 shader.");

        if (caseId == "09_PixelShaderUav" && report.Variants.Count > 0)
        {
            var uavs = report.Variants[0].WarpUavDiffs;
            var modified = uavs?.Sum(u => u.ModifiedNew) ?? 0;
            if (uavs is null || uavs.Count == 0 || modified == 0)
                errors.Add($"Expected PS UAV writeback (uavs={uavs?.Count ?? 0}, modified={modified}).");
        }

        if (caseId == "10_VertexId_MRT_RTArray" && report.Variants.Count > 0)
        {
            var targetCount = report.Variants[0].WarpTargetCount ?? 0;
            if (targetCount != 4)
                errors.Add($"Expected 4 MRT targets, got {targetCount}.");
        }

        if (caseId == "11_ClipNegative_And_AllDiscard" && report.Variants.Count >= 2)
        {
            if (report.Variants[0].WarpProbeMode != "negative")
                errors.Add($"Expected Pass 0 probeMode='negative', got '{report.Variants[0].WarpProbeMode}'.");
            if (report.Variants[1].WarpProbeMode != "all-discard-verified")
                errors.Add($"Expected Pass 1 probeMode='all-discard-verified', got '{report.Variants[1].WarpProbeMode}'.");
        }
    }

    private static CorpusCaseResult RunComputeCase(
        string unityDir,
        ComputeCaseSpec spec,
        string computePath,
        string caseDir,
        UnityShaderCompilerClient usc,
        out string? contractPath)
    {
        var built = UnityCorpusContractBuilder.BuildComputeContract(spec.Id, computePath, caseDir, usc);
        contractPath = built.ContractPath;
        if (built.ContractPath is null)
            return new CorpusCaseResult(spec.Id, Passed: false, built.Errors);

        var report = ComputeVerificationRunner.Run(new ShaderVerificationRequest(
            UnityDir: unityDir,
            ContractPath: built.ContractPath,
            ShaderPath: computePath,
            ProjectDir: null,
            ColorSpace: null,
            LightmapEncoding: null,
            DumpDxbcDir: null));

        var errors = new List<string>(report.GlobalErrors);
        foreach (var k in report.Kernels)
        {
            foreach (var err in k.Errors)
                errors.Add($"{k.Kernel}/{k.Tag}: {err}");
        }

        return new CorpusCaseResult(spec.Id, report.Passed && errors.Count == 0, errors);
    }

    private static CorpusNegativeResult RunNegativeCase(
        string unityDir,
        NegativeCaseSpec neg,
        string negPath,
        string baseContractPath)
    {
        var request = new ShaderVerificationRequest(
            UnityDir: unityDir,
            ContractPath: baseContractPath,
            ShaderPath: negPath,
            ProjectDir: null,
            ColorSpace: null,
            LightmapEncoding: null,
            DumpDxbcDir: null);

        if (!neg.IsCompute)
        {
            var report = ShaderVerificationRunner.Run(request);
            var errs = report.GlobalErrors
                .Concat(report.Variants.SelectMany(v => v.Errors.Select(e => $"p{v.Pass}/{v.Tag}: {e}")))
                .ToList();

            var caught = neg.Id switch
            {
                "NEG01_MathBug" => !report.Passed && errs.Count > 0 && report.Variants.Any(v => v.WarpOk == false),
                "NEG02_BrokenVS" => !report.Passed && errs.Count > 0 &&
                                    report.Variants.Any(v => v.Pass == 1 && !v.Passed && v.WarpPsInvocationsNew == 0),
                _ => !report.Passed && errs.Count > 0,
            };

            return new CorpusNegativeResult(neg.Id, caught, errs);
        }

        var computeReport = ComputeVerificationRunner.Run(request);
        var computeErrs = computeReport.GlobalErrors
            .Concat(computeReport.Kernels.SelectMany(k => k.Errors.Select(e => $"{k.Kernel}/{k.Tag}: {e}")))
            .ToList();

        var computeCaught = neg.Id switch
        {
            "NEG03_WrongNumthreads" => !computeReport.Passed &&
                                       computeErrs.Any(e => e.Contains("ThreadGroupSize mismatch", StringComparison.Ordinal)),
            "NEG04_ComputeMathBug" => !computeReport.Passed &&
                                      computeErrs.Count > 0 &&
                                      computeReport.Kernels.Any(k =>
                                          k.Kernel == "KReduce" &&
                                          !k.Passed &&
                                          (k.UavDiffs?.Sum(u => u.BitwiseMismatches) ?? 0) > 0),
            _ => !computeReport.Passed && computeErrs.Count > 0,
        };

        return new CorpusNegativeResult(neg.Id, computeCaught, computeErrs);
    }

    private static void StageCorpusFixtures(string destinationDir)
    {
        var sourceDir = Path.Combine(AppContext.BaseDirectory, "Fixtures", "Corpus");
        if (!Directory.Exists(sourceDir))
            throw new DirectoryNotFoundException($"Corpus fixtures directory not found at '{sourceDir}'.");

        foreach (var subDir in new[] { "shaders", "computes", "negatives" })
        {
            var srcSub = Path.Combine(sourceDir, subDir);
            var dstSub = Path.Combine(destinationDir, subDir);
            Directory.CreateDirectory(dstSub);
            foreach (var file in Directory.EnumerateFiles(srcSub))
                File.Copy(file, Path.Combine(dstSub, Path.GetFileName(file)), overwrite: true);
        }
    }

    private static bool HasUnityShaderCompiler(string unityDir) =>
        File.Exists(Path.Combine(unityDir, "Editor", "Data", "Tools", "UnityShaderCompiler.exe"));

    private static string NormalizeHostPath(string path)
    {
        if (OperatingSystem.IsWindows())
        {
            var slashPath = path.Replace('\\', '/');
            if (slashPath.Length > 6 &&
                slashPath.StartsWith("/mnt/", StringComparison.OrdinalIgnoreCase) &&
                char.IsAsciiLetter(slashPath[5]) &&
                slashPath[6] == '/')
            {
                return $"{char.ToUpperInvariant(slashPath[5])}:\\{slashPath[7..].Replace('/', '\\')}";
            }
        }

        return path;
    }

    private sealed record GraphicsCaseSpec(string Id, string FileName, UscGraphicsTier GraphicsTier);

    private sealed record ComputeCaseSpec(string Id, string FileName);

    private sealed record NegativeCaseSpec(string Id, string FileName, bool IsCompute, string BaseCaseId);
}
