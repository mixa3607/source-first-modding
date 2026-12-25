using System.Text.Json;
using Sfm.Common.Models;
using Sfm.ShaderVerifier.Models;
using Sfm.ShaderVerifier.Validation;
using Sfm.ShaderVerifier.Validation.ShaderLab;
using Sfm.UnityShaderCompiler;
using Xunit;

namespace Sfm.ShaderVerifier.Tests;

public sealed class ValidationTests : IDisposable
{
    private readonly string _temp = Directory.CreateTempSubdirectory("sfm-sv-val-").FullName;

    public void Dispose()
    {
        if (Directory.Exists(_temp))
            Directory.Delete(_temp, recursive: true);
    }

    [Fact]
    public void CheckVsPsLinkageDetectsMissingPartialSwappedAndIgnoresUnusedAndSystemValues()
    {
        List<SignatureElement> vsOutputs =
        [
            new("SV_POSITION", 0, Register: 0, ComponentType: 3, Mask: 0xF, ReadWriteMask: 0x0),
            new("TEXCOORD", 0, Register: 1, ComponentType: 3, Mask: 0x3, ReadWriteMask: 0x0), // only xy written
            new("TEXCOORD", 2, Register: 2, ComponentType: 3, Mask: 0xF, ReadWriteMask: 0xC), // zw never written
            new("TEXCOORD", 3, Register: 3, ComponentType: 3, Mask: 0x3, ReadWriteMask: 0x0), // at o3
        ];

        List<SignatureElement> psInputs =
        [
            new("SV_POSITION", 0, Register: 0, ComponentType: 3, Mask: 0xF, ReadWriteMask: 0x0), // unused -> ignored
            new("TEXCOORD", 0, Register: 1, ComponentType: 3, Mask: 0xF, ReadWriteMask: 0x7), // needs xyz -> z missing
            new("TEXCOORD", 1, Register: 4, ComponentType: 3, Mask: 0x3, ReadWriteMask: 0x3), // completely missing
            new("TEXCOORD", 2, Register: 2, ComponentType: 3, Mask: 0xF, ReadWriteMask: 0x4), // reads z never written by VS
            new("TEXCOORD", 3, Register: 5, ComponentType: 3, Mask: 0x3, ReadWriteMask: 0x3), // wrong register v5 vs o3
            new("SV_IsFrontFace", 0, Register: 6, ComponentType: 1, Mask: 0x1, ReadWriteMask: 0x1), // system value -> ignored
        ];

        var issues = DxbcReflectionInspector.CheckVsPsLinkage(vsOutputs, psInputs);
        Assert.Equal(4, issues.Count);
        Assert.Contains(issues, i => i.Contains("TEXCOORD0", StringComparison.Ordinal));
        Assert.Contains(issues, i => i.Contains("TEXCOORD1", StringComparison.Ordinal));
        Assert.Contains(issues, i => i.Contains("TEXCOORD2", StringComparison.Ordinal));
        Assert.Contains(issues, i => i.Contains("TEXCOORD3", StringComparison.Ordinal) && i.Contains("o3", StringComparison.Ordinal));
    }

    [Fact]
    public void CountPixelTargetsAllowsZeroAndClampsAtFour()
    {
        Assert.Equal(0, DxbcReflectionInspector.CountPixelTargets(Array.Empty<SignatureElement>()));
        Assert.Equal(4, DxbcReflectionInspector.CountPixelTargets([
            new SignatureElement("SV_Target", 0, 0, 3, 0xF, 0),
            new SignatureElement("SV_Target", 3, 3, 3, 0xF, 0),
        ]));
        Assert.Equal(4, DxbcReflectionInspector.CountPixelTargets([
            new SignatureElement("SV_Target", 7, 7, 3, 0xF, 0),
        ]));
    }

    [Fact]
    public void CheckMaterialBindingLivenessChecksCombinedVsAndPsAndIgnoresUnityTextures()
    {
        var origVs = MakeBindings(vars: ["_Wind"], textures: ["unity_SpecCube0"]);
        var origPs = MakeBindings(vars: ["_Color", "_Cutoff"], textures: ["_MainTex", "_MaskTex"]);

        // _Wind moved from VS to PS (allowed!), _Cutoff dropped (flagged!), _MaskTex dropped (flagged!), unity_SpecCube0 absent (ignored!)
        var newVs = MakeBindings(vars: [], textures: []);
        var newPs = MakeBindings(vars: ["_Wind", "_Color"], textures: ["_MainTex"]);

        var props = new Dictionary<string, ShaderContractProperty>(StringComparer.Ordinal)
        {
            ["_Wind"] = new("_Wind", 2, [1]),
            ["_Color"] = new("_Color", 0, [1, 1, 1, 1]),
            ["_Cutoff"] = new("_Cutoff", 3, [0.5, 0, 1, 0]),
        };

        var missing = BindingValidator.CheckMaterialBindingLiveness(origVs, origPs, newVs, newPs, props);
        Assert.Equal(2, missing.Count);
        Assert.Contains(missing, m => m.Contains("_MaskTex", StringComparison.Ordinal));
        Assert.Contains(missing, m => m.Contains("_Cutoff", StringComparison.Ordinal));

        var hints = BindingValidator.CollectBindingHints(origVs, newVs, origPs, newPs);
        Assert.Contains(hints, h => h.Contains("PS orig-only textures: _MaskTex", StringComparison.Ordinal));
        Assert.Contains(hints, h => h.Contains("PS orig-only uniforms: _Cutoff", StringComparison.Ordinal));
        Assert.Contains(hints, h => h.Contains("PS new-only uniforms: _Wind", StringComparison.Ordinal));
    }

    [Fact]
    public void UnityProjectEnvironmentReadsProjectSettingsAndPackageRedirects()
    {
        var projDir = Path.Combine(_temp, "GameProj");
        var psDir = Path.Combine(projDir, "ProjectSettings");
        var assetsDir = Path.Combine(projDir, "Assets", "Shaders");
        var pkgLocal = Path.Combine(projDir, "Packages", "com.unity.urp");
        var pkgCache = Path.Combine(projDir, "Library", "PackageCache", "com.unity.core@14.0.11");
        var pkgCacheShadowed = Path.Combine(projDir, "Library", "PackageCache", "com.unity.urp@14.0.11");
        var unityData = Path.Combine(_temp, "UnityData");
        var builtIn = Path.Combine(unityData, "Resources", "PackageManager", "BuiltInPackages", "com.unity.ugui");

        foreach (var dir in new[] { psDir, assetsDir, pkgLocal, pkgCache, pkgCacheShadowed, builtIn })
            Directory.CreateDirectory(dir);

        var shaderFile = Path.Combine(assetsDir, "Test.shader");
        File.WriteAllText(shaderFile, "Shader \"Test\" {}");
        File.WriteAllText(
            Path.Combine(psDir, "ProjectSettings.asset"),
            """
            %YAML 1.1
            %TAG !u! tag:unity3d.com,2011:
            --- !u!129 &1
            PlayerSettings:
              m_ActiveColorSpace: 0
              m_BuildTargetGroupLightmapEncodingQuality:
              - m_BuildTarget: Android
                m_EncodingQuality: 0
              - m_BuildTarget: Standalone
                m_EncodingQuality: 1
              m_OtherField: 42
            """);

        Assert.Equal(projDir, UnityProjectEnvironment.FindEnclosingUnityProject(shaderFile));
        Assert.True(UnityProjectEnvironment.ResolveGammaColorSpace(null, projDir));
        Assert.False(UnityProjectEnvironment.ResolveGammaColorSpace("linear", projDir));
        Assert.Equal("rgbm", UnityProjectEnvironment.ResolveLightmapEncoding(null, projDir));
        Assert.Equal("hdr", UnityProjectEnvironment.ResolveLightmapEncoding("HDR", projDir));

        var redirects = UnityProjectEnvironment.CollectPackageRedirects(projDir, unityData);
        Assert.Equal(pkgLocal.Replace('\\', '/'), redirects["Packages/com.unity.urp"]);
        Assert.Equal(pkgCache.Replace('\\', '/'), redirects["Packages/com.unity.core"]);
        Assert.Equal(builtIn.Replace('\\', '/'), redirects["Packages/com.unity.ugui"]);
    }

    [Fact]
    public void StripCommentsAndExtractPropertiesBlockIgnoreCommentedAndBodyMatches()
    {
        const string src = """
            // Shader "Fake/Commented"
            Shader "Real/Name" {
                Properties {
                    // _Ghost ("Ghost", Float) = 0
                    /* _Block ("Block", Float) = 0 */
                    _MainTex ("Texture // not comment", 2D) = "white" {}
                }
                SubShader {
                    Pass {
                        CGPROGRAM
                        float _BodyOnly(float x) { return x; }
                        ENDCG
                    }
                }
            }
            """;

        var stripped = ShaderLabLexer.StripComments(src);
        Assert.DoesNotContain("Fake/Commented", stripped);
        Assert.DoesNotContain("_Ghost", stripped);
        Assert.DoesNotContain("_Block", stripped);
        Assert.Contains("Texture // not comment", stripped);

        var propsBlock = ShaderLabLexer.ExtractPropertiesBlock(stripped);
        Assert.NotNull(propsBlock);
        Assert.Contains("_MainTex", propsBlock);
        Assert.DoesNotContain("_BodyOnly", propsBlock);
    }

    [Fact]
    public void MultiStageLinkageChecksHsDsPatchConstantsAndBufferUavLiveness()
    {
        var vs = new DxbcStageInfo(
            [],
            [new SignatureElement("TEXCOORD", 0, 0, 3, 0xF, 0x0)],
            DxbcStageInfo.Empty.Reflection);
        var hs = new DxbcStageInfo(
            [new SignatureElement("TEXCOORD", 0, 0, 3, 0xF, 0xF)],
            [new SignatureElement("TEXCOORD", 0, 0, 3, 0xF, 0x0)],
            DxbcStageInfo.Empty.Reflection,
            PatchConstants: [new SignatureElement("SV_TessFactor", 0, 0, 3, 0x1, 0x0)]);
        var ds = new DxbcStageInfo(
            [new SignatureElement("TEXCOORD", 0, 0, 3, 0xF, 0xF)],
            [new SignatureElement("SV_POSITION", 0, 0, 3, 0xF, 0x0)],
            DxbcStageInfo.Empty.Reflection,
            PatchConstants:
            [
                new SignatureElement("SV_TessFactor", 0, 0, 3, 0x1, 0x1),
                new SignatureElement("MY_PATCH", 0, 1, 3, 0xF, 0x3), // missing from HS patch constants!
            ]);
        var ps = new DxbcStageInfo(
            [new SignatureElement("SV_POSITION", 0, 0, 3, 0xF, 0x0)],
            [new SignatureElement("SV_Target", 0, 0, 3, 0xF, 0x0)],
            DxbcStageInfo.Empty.Reflection);

        var linkIssues = ShaderVerificationRunner.ValidatePipelineLinkage(vs, hs, ds, null, ps);
        var issue = Assert.Single(linkIssues);
        Assert.Contains("DS(patch)", issue, StringComparison.Ordinal);
        Assert.Contains("MY_PATCH0", issue, StringComparison.Ordinal);

        // Buffer & UAV liveness + ToStageBindings forwarding
        var origVs = BindingValidator.ToStageBindings(new ShaderStageParams(
            null, null, null,
            Buffers: [new ShaderSlotBinding("_PositionBuffer", 0), new ShaderSlotBinding("unity_InternalBuf", 1)],
            Uavs: null));
        var origPs = BindingValidator.ToStageBindings(new ShaderStageParams(
            null, null, null,
            Buffers: null,
            Uavs: [new ShaderSlotBinding("_OutUav", 1)]));
        var newVs = new CompiledStageBindings();
        var newPs = new CompiledStageBindings();

        var missing = BindingValidator.CheckMaterialBindingLiveness(
            [("VS", origVs, newVs), ("PS", origPs, newPs)],
            new Dictionary<string, ShaderContractProperty>(StringComparer.Ordinal));
        Assert.Equal(2, missing.Count);
        Assert.Contains(missing, m => m.Contains("_PositionBuffer", StringComparison.Ordinal));
        Assert.Contains(missing, m => m.Contains("_OutUav", StringComparison.Ordinal));

        var hints = BindingValidator.CollectBindingHints([("VS", origVs, newVs), ("PS", origPs, newPs)]);
        Assert.Contains(hints, h => h.Contains("VS orig-only buffers: _PositionBuffer", StringComparison.Ordinal));
        Assert.Contains(hints, h => h.Contains("PS orig-only uavs: _OutUav", StringComparison.Ordinal));
    }

    [Fact]
    public void ResolveGraphicsTierPrioritizesExplicitThenContractThenTier1AutoDetect()
    {
        var tier1Contract = new ShaderContractDocument(
            "Test/Tier1",
            [],
            [
                new ShaderContractPass(0, "Normal", null, null,
                [
                    new ShaderContractVariant(
                        "base", [], "vs.dxbc", "ps.dxbc", null,
                        new ShaderStageParams(null, null, [new ShaderTextureBinding("unity_NHxRoughness", 0, 0)])),
                ]),
            ]);

        var plainContract = new ShaderContractDocument("Test/Plain", [], []);
        var explicitContract = new ShaderContractDocument("Test/Explicit", [], [], GraphicsTier: 2);
        var tier3WithManualBrdf3 = new ShaderContractDocument(
            "Test/HumanMetallic",
            [],
            [
                new ShaderContractPass(0, "Normal", null, new Dictionary<string, string> { ["LIGHTMODE"] = "FORWARDBASE" },
                [
                    new ShaderContractVariant(
                        "base", ["DIRECTIONAL"], "vs.dxbc", "ps.dxbc", null,
                        new ShaderStageParams(null, null, [new ShaderTextureBinding("unity_NHxRoughness", 0, 0)])),
                ]),
                new ShaderContractPass(2, "Normal", null, new Dictionary<string, string> { ["LIGHTMODE"] = "DEFERRED" },
                [
                    new ShaderContractVariant(
                        "base", [], "vs2.dxbc", "ps2.dxbc", null,
                        new ShaderStageParams(null, null, [new ShaderTextureBinding("_MainTex", 0, 0)])),
                ]),
            ]);
        var tier1WithDeferredSpecCube = new ShaderContractDocument(
            "Test/Tier1Deferred",
            [],
            [
                new ShaderContractPass(0, "Normal", null, new Dictionary<string, string> { ["LIGHTMODE"] = "FORWARDBASE" },
                [
                    new ShaderContractVariant(
                        "base", ["DIRECTIONAL"], "vs.dxbc", "ps.dxbc", null,
                        new ShaderStageParams(null, null, [new ShaderTextureBinding("unity_NHxRoughness", 0, 0)])),
                ]),
                new ShaderContractPass(2, "Normal", null, new Dictionary<string, string> { ["LIGHTMODE"] = "DEFERRED" },
                [
                    new ShaderContractVariant(
                        "base", [], "vs2.dxbc", "ps2.dxbc", null,
                        new ShaderStageParams(null, null, [new ShaderTextureBinding("unity_SpecCube0", 0, 0)])),
                ]),
            ]);

        Assert.Equal(UscGraphicsTier.Tier1, ShaderVerificationRunner.ResolveGraphicsTier(null, tier1Contract));
        Assert.Equal(UscGraphicsTier.Tier3, ShaderVerificationRunner.ResolveGraphicsTier(3, tier1Contract));
        Assert.Equal(UscGraphicsTier.Tier2, ShaderVerificationRunner.ResolveGraphicsTier(null, explicitContract));
        Assert.Equal(UscGraphicsTier.Tier1, ShaderVerificationRunner.ResolveGraphicsTier(1, explicitContract));
        Assert.Equal(UscGraphicsTier.Tier3, ShaderVerificationRunner.ResolveGraphicsTier(null, plainContract));
        Assert.Equal(UscGraphicsTier.Tier3, ShaderVerificationRunner.ResolveGraphicsTier(null, tier3WithManualBrdf3));
        Assert.Equal(UscGraphicsTier.Tier1, ShaderVerificationRunner.ResolveGraphicsTier(null, tier1WithDeferredSpecCube));
    }

    [Fact]
    public void VerificationReportsAndWarpEvalResultRoundTripJsonCollections()
    {
        var writeOpts = new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };
        var readOpts = new JsonSerializerOptions { PropertyNameCaseInsensitive = true };

        var variant = new VariantVerificationReport
        {
            Pass = 0,
            Tag = "base",
            Keywords = ["KW_A"],
            Passed = false,
            WarpChannelMae = [0.001, 0.002, 0.003, 0.004],
            WarpProbeMode = "negative",
            WarpPsInvocationsOrig = 4096,
            WarpPsInvocationsNew = 4096,
            LinkageIssues = ["link issue"],
            MissingBindings = ["missing buf"],
            BindingHints = ["hint"],
            Errors = ["VS compile failed: syntax error"],
            WarpUavDiffs =
            [
                new ComputeUavDiffReport
                {
                    Name = "_Out",
                    OrigSlot = 1,
                    NewSlot = 1,
                    Kind = "RWStructuredBuffer",
                    Ok = true,
                    TotalElements = 1024,
                    ModifiedOrig = 64,
                    ModifiedNew = 64,
                },
            ],
        };
        var report = new ShaderVerificationReport("Test/S", false, 12, ["global err"], [variant]);
        var rtReport = JsonSerializer.Deserialize<ShaderVerificationReport>(
            JsonSerializer.Serialize(report, writeOpts), readOpts);

        Assert.NotNull(rtReport);
        Assert.Equal(["global err"], rtReport.GlobalErrors);
        Assert.Equal(["VS compile failed: syntax error"], rtReport.Variants[0].Errors);
        Assert.NotNull(rtReport.Variants[0].WarpChannelMae);
        Assert.Equal([0.001, 0.002, 0.003, 0.004], rtReport.Variants[0].WarpChannelMae!);
        Assert.Equal("negative", rtReport.Variants[0].WarpProbeMode);
        Assert.Equal(4096ul, rtReport.Variants[0].WarpPsInvocationsOrig);
        Assert.Single(rtReport.Variants[0].WarpUavDiffs!);

        var computeReport = new ComputeVerificationReport(
            "Test/CS",
            false,
            25,
            [],
            [
                new ComputeKernelVerificationReport
                {
                    Kernel = "CSMain",
                    Tag = "base",
                    Keywords = [],
                    Passed = false,
                    ThreadGroupSizeOrig = [8, 8, 1],
                    ThreadGroupSizeNew = [4, 4, 1],
                    Errors = ["ThreadGroupSize mismatch"],
                },
            ]);
        var rtCompute = JsonSerializer.Deserialize<ComputeVerificationReport>(
            JsonSerializer.Serialize(computeReport, writeOpts), readOpts);
        Assert.NotNull(rtCompute);
        Assert.Equal(["ThreadGroupSize mismatch"], rtCompute.Kernels[0].Errors);
        Assert.NotNull(rtCompute.Kernels[0].ThreadGroupSizeOrig);
        Assert.Equal([8u, 8u, 1u], rtCompute.Kernels[0].ThreadGroupSizeOrig!);

        var eval = new WarpEvalResult { ChannelMae = [0.1, 0.2, 0.3, 0.4] };
        var rtEval = JsonSerializer.Deserialize<WarpEvalResult>(
            JsonSerializer.Serialize(eval, writeOpts), readOpts);
        Assert.NotNull(rtEval);
        Assert.Equal([0.1, 0.2, 0.3, 0.4], rtEval.ChannelMae);
    }

    private static CompiledStageBindings MakeBindings(string[] vars, string[] textures)
    {
        var b = new CompiledStageBindings();
        if (vars.Length > 0)
        {
            var cb = new ShaderCbLayout { Name = "$Globals", Size = vars.Length * 16, Slot = 0 };
            for (var i = 0; i < vars.Length; i++)
                cb.Vars.Add(new ShaderVarBinding(vars[i], i * 16, IsMatrix: false, 1, 4, 0));
            b.ConstantBuffers["$Globals"] = cb;
        }

        for (var i = 0; i < textures.Length; i++)
            b.Textures.Add(new ShaderTexSlot(textures[i], i, i));
        return b;
    }
}
