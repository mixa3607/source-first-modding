using System.Text.Json;
using Sfm.Common.Models;
using Sfm.ShaderVerifier.Validation.ShaderLab;
using Xunit;

namespace Sfm.ShaderVerifier.Tests;

public sealed class ShaderLabStateValidatorTests
{
    private static readonly JsonSerializerOptions ReadJsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
    };

    private static readonly JsonSerializerOptions WriteJsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
    };

    private static ShaderStateValue Lit(double v) => new(v);

    private static ShaderStateValue Prop(string name) => new(0, name);

    private static ShaderContractPassState DefaultPassState(
        ShaderStateValue? cull = null,
        ShaderStateValue? zWrite = null,
        ShaderStateValue? zTest = null,
        ShaderContractBlendState? blend = null,
        ShaderStateValue? offsetFactor = null,
        ShaderStateValue? offsetUnits = null,
        ShaderStateValue? alphaToMask = null,
        ShaderContractStencilState? stencil = null) =>
        new(
            Cull: cull ?? Lit(2),
            ZWrite: zWrite ?? Lit(1),
            ZTest: zTest ?? Lit(4),
            Blend: blend ?? new ShaderContractBlendState(
                SrcBlend: Lit(1),
                DestBlend: Lit(0),
                SrcBlendAlpha: Lit(1),
                DestBlendAlpha: Lit(0),
                BlendOp: Lit(0),
                BlendOpAlpha: Lit(0),
                ColorMask: Lit(15)),
            OffsetFactor: offsetFactor ?? Lit(0),
            OffsetUnits: offsetUnits ?? Lit(0),
            AlphaToMask: alphaToMask ?? Lit(0),
            Stencil: stencil ?? new ShaderContractStencilState(
                Ref: Lit(0),
                ReadMask: Lit(255),
                WriteMask: Lit(255),
                Comp: Lit(8),
                Pass: Lit(0),
                Fail: Lit(0),
                ZFail: Lit(0)));

    private static List<string> Validate(string source, ShaderContractDocument contract) =>
        ShaderLabStateValidator.Validate(ShaderLabLexer.StripComments(source), contract);

    [Fact]
    public void DefaultPassAndDefaultStencilBlockBothMatchUnityDefaults()
    {
        var contract = new ShaderContractDocument(
            "Test/Default",
            [],
            [new ShaderContractPass(0, "Normal", null, new Dictionary<string, string>(), [], DefaultPassState())]);

        const string minimal = """
            Shader "Test/Default"
            {
                SubShader
                {
                    Pass
                    {
                        CGPROGRAM
                        // Cull Off ZTest Always inside HLSL must be ignored!
                        float4 frag() : SV_Target { return 1; }
                        ENDCG
                    }
                }
            }
            """;

        const string explicitDefaultStencil = """
            Shader "Test/Default"
            {
                SubShader
                {
                    Pass
                    {
                        Stencil { Ref 0 Comp Always }
                        CGPROGRAM
                        float4 frag() : SV_Target { return 1; }
                        ENDCG
                    }
                }
            }
            """;

        Assert.Empty(Validate(minimal, contract));
        Assert.Empty(Validate(explicitDefaultStencil, contract));
    }

    [Fact]
    public void AlwaysOnTopWithZTestOffPassesAndMissingZTestOffFails()
    {
        var state = DefaultPassState(
            cull: Lit(0),
            zWrite: Lit(0),
            zTest: Lit(0), // CompareFunction.Disabled -> ZTest Off (T-32 root cause!)
            blend: new ShaderContractBlendState(
                SrcBlend: Lit(5),
                DestBlend: Lit(10),
                SrcBlendAlpha: Lit(5),
                DestBlendAlpha: Lit(10),
                BlendOp: Lit(0),
                BlendOpAlpha: Lit(0),
                ColorMask: Lit(15)));
        var contract = new ShaderContractDocument(
            "UI/AlwaysOnTop",
            [],
            [new ShaderContractPass(0, "Normal", null, new Dictionary<string, string>(), [], state)],
            SubShaderTags: new Dictionary<string, string>
            {
                ["QUEUE"] = "Transparent",
                ["RenderType"] = "Transparent",
                ["IGNOREPROJECTOR"] = "true",
            });

        const string fixedShader = """
            Shader "UI/AlwaysOnTop"
            {
                SubShader
                {
                    Tags { "IgnoreProjector" = "True" "Queue" = "Transparent" "RenderType" = "Transparent" }
                    Pass
                    {
                        Cull Off
                        ZWrite Off
                        ZTest Off
                        Blend SrcAlpha OneMinusSrcAlpha
                        CGPROGRAM
                        ENDCG
                    }
                }
            }
            """;

        const string brokenMissingZTest = """
            Shader "UI/AlwaysOnTop"
            {
                SubShader
                {
                    Tags { "IgnoreProjector" = "True" "Queue" = "Transparent" "RenderType" = "Transparent" }
                    Pass
                    {
                        Cull Off
                        ZWrite Off
                        Blend SrcAlpha OneMinusSrcAlpha
                        CGPROGRAM
                        ENDCG
                    }
                }
            }
            """;

        const string brokenWrongZTestAlways = """
            Shader "UI/AlwaysOnTop"
            {
                SubShader
                {
                    Tags { "IgnoreProjector" = "True" "Queue" = "Transparent" "RenderType" = "Transparent" }
                    Pass
                    {
                        Cull Off
                        ZWrite Off
                        ZTest Always
                        Blend SrcAlpha OneMinusSrcAlpha
                        CGPROGRAM
                        ENDCG
                    }
                }
            }
            """;

        Assert.Empty(Validate(fixedShader, contract));

        var missingErrs = Validate(brokenMissingZTest, contract);
        var err = Assert.Single(missingErrs);
        Assert.Contains("ZTest", err, StringComparison.Ordinal);
        Assert.Contains("Off (0)", err, StringComparison.Ordinal);
        Assert.Contains("LEqual (4)", err, StringComparison.Ordinal);

        var alwaysErrs = Validate(brokenWrongZTestAlways, contract);
        var alwaysErr = Assert.Single(alwaysErrs);
        Assert.Contains("ZTest", alwaysErr, StringComparison.Ordinal);
        Assert.Contains("Off (0)", alwaysErr, StringComparison.Ordinal);
        Assert.Contains("Always (8)", alwaysErr, StringComparison.Ordinal);
    }

    [Fact]
    public void ExplicitRenderStatesAndMultiRtCommandsMatchAndDetectEveryRegression()
    {
        var state = DefaultPassState(
            cull: Lit(1), // Front
            zWrite: Lit(0), // Off
            zTest: Lit(8), // Always
            blend: new ShaderContractBlendState(
                SrcBlend: Lit(1), // One
                DestBlend: Lit(10), // OneMinusSrcAlpha
                SrcBlendAlpha: Lit(0), // Zero
                DestBlendAlpha: Lit(0), // Zero
                BlendOp: Lit(2), // RevSub
                BlendOpAlpha: Lit(4), // Max
                ColorMask: Lit(14)), // RGB
            offsetFactor: Lit(-1),
            offsetUnits: Lit(-50),
            alphaToMask: Lit(1), // On
            stencil: new ShaderContractStencilState(
                Ref: Lit(3),
                ReadMask: Lit(127),
                WriteMask: Lit(63),
                Comp: Lit(6), // NotEqual
                Pass: Lit(2), // Replace
                Fail: Lit(1), // Zero
                ZFail: Lit(3))); // IncrSat

        var contract = new ShaderContractDocument(
            "Test/AllStates",
            [],
            [
                new ShaderContractPass(
                    0,
                    "Normal",
                    null,
                    new Dictionary<string, string> { ["LIGHTMODE"] = "ForwardBase" },
                    [],
                    state),
            ]);

        const string valid = """
            Shader "Test/AllStates"
            {
                SubShader
                {
                    Pass
                    {
                        Tags { "LightMode" = "ForwardBase" }
                        Cull Front
                        ZWrite Off
                        ZTest Always
                        Blend 0 One OneMinusSrcAlpha, Zero Zero
                        Blend 1 SrcAlpha One
                        BlendOp 0 RevSub, Max
                        BlendOp 1 Min
                        ColorMask RGB 0
                        ColorMask 0 1
                        Offset -1, -50
                        AlphaToMask On
                        Stencil
                        {
                            Ref 3
                            ReadMask 127
                            WriteMask 63
                            Comp NotEqual
                            Pass Replace
                            Fail Zero
                            ZFail IncrSat
                            CompBack Always
                        }
                        CGPROGRAM
                        ENDCG
                    }
                }
            }
            """;

        Assert.Empty(Validate(valid, contract));

        // Flip every single state field and verify each produces a distinct error.
        const string allWrong = """
            Shader "Test/AllStates"
            {
                SubShader
                {
                    Pass
                    {
                        Tags { "LightMode" = "ForwardAdd" }
                        Cull Back
                        ZWrite On
                        ZTest LEqual
                        Blend SrcAlpha OneMinusSrcAlpha
                        BlendOp Add
                        ColorMask 0
                        Offset 0, 0
                        AlphaToMask Off
                        Stencil
                        {
                            Ref 9
                            ReadMask 255
                            WriteMask 255
                            Comp Equal
                            Pass Keep
                            Fail Invert
                            ZFail DecrSat
                        }
                        CGPROGRAM
                        ENDCG
                    }
                }
            }
            """;

        var errs = Validate(allWrong, contract);
        Assert.Contains(errs, e => e.Contains("Cull", StringComparison.Ordinal));
        Assert.Contains(errs, e => e.Contains("ZWrite", StringComparison.Ordinal));
        Assert.Contains(errs, e => e.Contains("ZTest", StringComparison.Ordinal));
        Assert.Contains(errs, e => e.Contains("Blend expected", StringComparison.Ordinal));
        Assert.Contains(errs, e => e.Contains("BlendOp expected", StringComparison.Ordinal));
        Assert.Contains(errs, e => e.Contains("ColorMask", StringComparison.Ordinal));
        Assert.Contains(errs, e => e.Contains("Offset expected", StringComparison.Ordinal));
        Assert.Contains(errs, e => e.Contains("AlphaToMask", StringComparison.Ordinal));
        Assert.Contains(errs, e => e.Contains("Stencil.Ref", StringComparison.Ordinal));
        Assert.Contains(errs, e => e.Contains("Stencil.ReadMask", StringComparison.Ordinal));
        Assert.Contains(errs, e => e.Contains("Stencil.WriteMask", StringComparison.Ordinal));
        Assert.Contains(errs, e => e.Contains("Stencil.Comp", StringComparison.Ordinal));
        Assert.Contains(errs, e => e.Contains("Stencil.Pass", StringComparison.Ordinal));
        Assert.Contains(errs, e => e.Contains("Stencil.Fail", StringComparison.Ordinal));
        Assert.Contains(errs, e => e.Contains("Stencil.ZFail", StringComparison.Ordinal));
        Assert.Contains(errs, e => e.Contains("LightMode", StringComparison.Ordinal));
    }

    [Fact]
    public void DynamicPropertyStateBindingsMatchExactNamesAndRejectLiteralsOrWrongNames()
    {
        var state = DefaultPassState(
            cull: Prop("_Cull"),
            zWrite: Prop("_ZWrite"),
            zTest: Prop("unity_GUIZTestMode"),
            blend: new ShaderContractBlendState(
                SrcBlend: Prop("_SrcBlend"),
                DestBlend: Lit(1), // Mixed dynamic + literal (`Blend [_SrcBlend] One`)
                SrcBlendAlpha: Prop("_SrcBlend"),
                DestBlendAlpha: Lit(1),
                BlendOp: Prop("_BlendOp"),
                BlendOpAlpha: Prop("_BlendOpAlpha"),
                ColorMask: Prop("_ColorMask")),
            offsetFactor: Prop("_OffsetFactor"),
            offsetUnits: Lit(-1),
            alphaToMask: Prop("_AlphaToMask"),
            stencil: new ShaderContractStencilState(
                Ref: Prop("_Stencil"),
                ReadMask: Prop("_StencilReadMask"),
                WriteMask: Prop("_StencilWriteMask"),
                Comp: Prop("_StencilComp"),
                Pass: Prop("_StencilOp"),
                Fail: Lit(0),
                ZFail: Lit(0)));

        var contract = new ShaderContractDocument(
            "Test/DynamicState",
            [],
            [new ShaderContractPass(0, "Normal", null, new Dictionary<string, string>(), [], state)]);

        const string valid = """
            Shader "Test/DynamicState"
            {
                SubShader
                {
                    Pass
                    {
                        Cull [_Cull]
                        ZWrite [_ZWrite]
                        ZTest [unity_GUIZTestMode]
                        Blend [_SrcBlend] One
                        BlendOp [_BlendOp], [_BlendOpAlpha]
                        ColorMask [_ColorMask]
                        Offset [_OffsetFactor], -1
                        AlphaToMask [_AlphaToMask]
                        Stencil
                        {
                            Ref [_Stencil]
                            ReadMask [_StencilReadMask]
                            WriteMask [_StencilWriteMask]
                            Comp [_StencilComp]
                            Pass [_StencilOp]
                        }
                        CGPROGRAM
                        ENDCG
                    }
                }
            }
            """;

        Assert.Empty(Validate(valid, contract));

        // Using literals where [PropertyName] is expected or wrong property name must fail.
        const string wrongPropAndLiterals = """
            Shader "Test/DynamicState"
            {
                SubShader
                {
                    Pass
                    {
                        Cull Off
                        ZWrite [_WrongZWrite]
                        ZTest [unity_GUIZTestMode]
                        Blend SrcAlpha One
                        BlendOp [_BlendOp], [_BlendOpAlpha]
                        ColorMask [_ColorMask]
                        Offset [_OffsetFactor], -1
                        AlphaToMask [_AlphaToMask]
                        Stencil
                        {
                            Ref [_Stencil]
                            ReadMask [_StencilReadMask]
                            WriteMask [_StencilWriteMask]
                            Comp [_StencilComp]
                            Pass [_StencilOp]
                        }
                        CGPROGRAM
                        ENDCG
                    }
                }
            }
            """;

        var errs = Validate(wrongPropAndLiterals, contract);
        Assert.Equal(3, errs.Count);
        Assert.Contains(errs, e => e.Contains("Cull", StringComparison.Ordinal) && e.Contains("[_Cull]", StringComparison.Ordinal));
        Assert.Contains(errs, e => e.Contains("ZWrite", StringComparison.Ordinal) && e.Contains("[_ZWrite]", StringComparison.Ordinal) && e.Contains("[_WrongZWrite]", StringComparison.Ordinal));
        Assert.Contains(errs, e => e.Contains("Blend", StringComparison.Ordinal) && e.Contains("[_SrcBlend]", StringComparison.Ordinal));

        // Using [PropertyName] where literal is expected must also fail.
        var literalContract = new ShaderContractDocument(
            "Test/LitOnly",
            [],
            [new ShaderContractPass(0, "Normal", null, new Dictionary<string, string>(), [], DefaultPassState(cull: Lit(0)))]);
        const string propInsteadOfLiteral = """
            Shader "Test/LitOnly"
            {
                SubShader { Pass { Cull [_Cull] CGPROGRAM ENDCG } }
            }
            """;
        var litErrs = Validate(propInsteadOfLiteral, literalContract);
        var litErr = Assert.Single(litErrs);
        Assert.Contains("Cull", litErr, StringComparison.Ordinal);
        Assert.Contains("Off (0)", litErr, StringComparison.Ordinal);
        Assert.Contains("[_Cull]", litErr, StringComparison.Ordinal);
    }

    [Fact]
    public void CategorySubShaderInheritancePassOverrideAndGrabUsePassAlignmentWork()
    {
        var contract = new ShaderContractDocument(
            "Test/MultiPass",
            [],
            [
                new ShaderContractPass(0, "GrabPass", null, null, []),
                new ShaderContractPass(
                    1,
                    "Normal",
                    null,
                    new Dictionary<string, string>(),
                    [],
                    DefaultPassState(
                        cull: Lit(0),
                        zWrite: Lit(0),
                        blend: new ShaderContractBlendState(
                            SrcBlend: Lit(5),
                            DestBlend: Lit(10),
                            SrcBlendAlpha: Lit(5),
                            DestBlendAlpha: Lit(10),
                            BlendOp: Lit(0),
                            BlendOpAlpha: Lit(0),
                            ColorMask: Lit(15)))),
                new ShaderContractPass(2, "UsePass", "Standard/SHADOWCASTER", null, []),
                new ShaderContractPass(
                    3,
                    "Normal",
                    null,
                    new Dictionary<string, string>(),
                    [],
                    DefaultPassState(
                        cull: Lit(1), // Overridden by Pass 3!
                        zWrite: Lit(1), // Overridden by Pass 3!
                        blend: new ShaderContractBlendState(
                            SrcBlend: Lit(1), // Blend Off overrides SubShader blend
                            DestBlend: Lit(0),
                            SrcBlendAlpha: Lit(1),
                            DestBlendAlpha: Lit(0),
                            BlendOp: Lit(0),
                            BlendOpAlpha: Lit(0),
                            ColorMask: Lit(0)))),
            ]);

        const string shader = """
            Shader "Test/MultiPass"
            {
                Category
                {
                    Cull Off
                    SubShader
                    {
                        ZWrite Off
                        Blend SrcAlpha OneMinusSrcAlpha
                        GrabPass { "_GrabTexture" }
                        Pass
                        {
                            CGPROGRAM
                            ENDCG
                        }
                        UsePass "Standard/SHADOWCASTER"
                        Pass
                        {
                            Cull Front
                            ZWrite On
                            Blend Off
                            ColorMask 0
                            CGPROGRAM
                            ENDCG
                        }
                    }
                }
            }
            """;

        Assert.Empty(Validate(shader, contract));
    }

    [Fact]
    public void SurfaceShadersValidateStandardAlphaFadeDecalBlendAndMixedExplicitPass()
    {
        // 1. Alpha:fade surface shader (ForwardBase, ForwardAdd, Meta all get ZWrite Off + ColorMask RGB)
        var alphaFadeContract = new ShaderContractDocument(
            "Test/AlphaFadeSurf",
            [],
            [
                new ShaderContractPass(0, "Normal", null, new Dictionary<string, string> { ["LIGHTMODE"] = "FORWARDBASE" }, [],
                    DefaultPassState(
                        zWrite: Lit(0),
                        blend: new ShaderContractBlendState(Lit(5), Lit(10), Lit(5), Lit(10), Lit(0), Lit(0), Lit(14)))),
                new ShaderContractPass(1, "Normal", null, new Dictionary<string, string> { ["LIGHTMODE"] = "FORWARDADD" }, [],
                    DefaultPassState(
                        zWrite: Lit(0),
                        blend: new ShaderContractBlendState(Lit(5), Lit(1), Lit(5), Lit(1), Lit(0), Lit(0), Lit(14)))),
                new ShaderContractPass(2, "Normal", null, new Dictionary<string, string> { ["LIGHTMODE"] = "META" }, [],
                    DefaultPassState(
                        cull: Lit(0),
                        zWrite: Lit(0),
                        blend: new ShaderContractBlendState(Lit(1), Lit(0), Lit(1), Lit(0), Lit(0), Lit(0), Lit(14)))),
            ]);

        const string alphaFadeShader = """
            Shader "Test/AlphaFadeSurf"
            {
                SubShader
                {
                    CGPROGRAM
                    #pragma surface surf Lambert alpha:fade
                    ENDCG
                }
            }
            """;
        Assert.Empty(Validate(alphaFadeShader, alphaFadeContract));

        // 2. Decal:blend surface shader (Meta retains ZWrite On + ColorMask RGBA)
        var decalContract = new ShaderContractDocument(
            "Test/DecalSurf",
            [],
            [
                new ShaderContractPass(0, "Normal", null, new Dictionary<string, string> { ["LIGHTMODE"] = "FORWARDBASE" }, [],
                    DefaultPassState(
                        zWrite: Lit(0),
                        blend: new ShaderContractBlendState(Lit(5), Lit(10), Lit(5), Lit(10), Lit(0), Lit(0), Lit(14)))),
                new ShaderContractPass(1, "Normal", null, new Dictionary<string, string> { ["LIGHTMODE"] = "FORWARDADD" }, [],
                    DefaultPassState(
                        zWrite: Lit(0),
                        blend: new ShaderContractBlendState(Lit(5), Lit(1), Lit(5), Lit(1), Lit(0), Lit(0), Lit(14)))),
                new ShaderContractPass(2, "Normal", null, new Dictionary<string, string> { ["LIGHTMODE"] = "META" }, [],
                    DefaultPassState(cull: Lit(0))),
            ]);

        const string decalShader = """
            Shader "Test/DecalSurf"
            {
                SubShader
                {
                    CGPROGRAM
                    #pragma surface surf Lambert decal:blend
                    ENDCG
                }
            }
            """;
        Assert.Empty(Validate(decalShader, decalContract));

        // 3. Double-sided opaque surface shader: missing Cull Off MUST fail!
        var doubleSidedContract = new ShaderContractDocument(
            "Test/WaterSurf",
            [],
            [
                new ShaderContractPass(0, "Normal", null, new Dictionary<string, string> { ["LIGHTMODE"] = "FORWARDBASE" }, [],
                    DefaultPassState(cull: Lit(0))),
                new ShaderContractPass(1, "Normal", null, new Dictionary<string, string> { ["LIGHTMODE"] = "FORWARDADD" }, [],
                    DefaultPassState(
                        cull: Lit(0),
                        zWrite: Lit(0),
                        blend: new ShaderContractBlendState(Lit(1), Lit(1), Lit(1), Lit(1), Lit(0), Lit(0), Lit(15)))),
                new ShaderContractPass(2, "Normal", null, new Dictionary<string, string> { ["LIGHTMODE"] = "SHADOWCASTER" }, [],
                    DefaultPassState(cull: Lit(0))),
                new ShaderContractPass(3, "Normal", null, new Dictionary<string, string> { ["LIGHTMODE"] = "META" }, [],
                    DefaultPassState(cull: Lit(0))),
            ]);

        const string validWater = """
            Shader "Test/WaterSurf"
            {
                SubShader
                {
                    Cull Off
                    CGPROGRAM
                    #pragma surface surf Standard addshadow
                    ENDCG
                }
            }
            """;
        const string brokenWaterMissingCull = """
            Shader "Test/WaterSurf"
            {
                SubShader
                {
                    CGPROGRAM
                    #pragma surface surf Standard addshadow
                    ENDCG
                }
            }
            """;
        Assert.Empty(Validate(validWater, doubleSidedContract));
        var waterErrs = Validate(brokenWaterMissingCull, doubleSidedContract);
        Assert.Equal(3, waterErrs.Count); // ForwardBase, ForwardAdd, ShadowCaster all expect Cull Off; Meta is always Cull Off.
        Assert.All(waterErrs, e => Assert.Contains("Cull", e, StringComparison.Ordinal));

        // 4. Mixed explicit Pass + #pragma surface (Oculus/Underlay Transparent Occluder pattern)
        var mixedContract = new ShaderContractDocument(
            "Test/MixedSurf",
            [],
            [
                new ShaderContractPass(0, "Normal", null, new Dictionary<string, string>(), [],
                    DefaultPassState(
                        blend: new ShaderContractBlendState(Lit(5), Lit(10), Lit(5), Lit(10), Lit(0), Lit(0), Lit(0)))),
                new ShaderContractPass(1, "Normal", null, new Dictionary<string, string> { ["LIGHTMODE"] = "FORWARDBASE" }, [],
                    DefaultPassState(
                        blend: new ShaderContractBlendState(Lit(5), Lit(10), Lit(5), Lit(10), Lit(0), Lit(0), Lit(15)))),
                new ShaderContractPass(2, "Normal", null, new Dictionary<string, string> { ["LIGHTMODE"] = "FORWARDADD" }, [],
                    DefaultPassState(
                        zWrite: Lit(0),
                        blend: new ShaderContractBlendState(Lit(1), Lit(1), Lit(1), Lit(1), Lit(0), Lit(0), Lit(15)))),
            ]);

        const string validMixed = """
            Shader "Test/MixedSurf"
            {
                SubShader
                {
                    Blend SrcAlpha OneMinusSrcAlpha
                    Pass
                    {
                        ColorMask 0
                        CGPROGRAM
                        ENDCG
                    }
                    CGPROGRAM
                    #pragma surface surf Lambert keepalpha
                    ENDCG
                }
            }
            """;
        const string brokenMixedBlendInPass0Only = """
            Shader "Test/MixedSurf"
            {
                SubShader
                {
                    Pass
                    {
                        Blend SrcAlpha OneMinusSrcAlpha
                        ColorMask 0
                        CGPROGRAM
                        ENDCG
                    }
                    CGPROGRAM
                    #pragma surface surf Lambert keepalpha
                    ENDCG
                }
            }
            """;
        Assert.Empty(Validate(validMixed, mixedContract));
        var mixedErrs = Validate(brokenMixedBlendInPass0Only, mixedContract);
        var mixedErr = Assert.Single(mixedErrs);
        Assert.Contains("Pass 1", mixedErr, StringComparison.Ordinal);
        Assert.Contains("Blend", mixedErr, StringComparison.Ordinal);
    }

    [Fact]
    public void SubShaderTagsValidateQueueNormalizationRenderTypeAndIgnoreProjector()
    {
        var contract = new ShaderContractDocument(
            "Test/Tags",
            [],
            [],
            SubShaderTags: new Dictionary<string, string>
            {
                ["QUEUE"] = "AlphaTest+0",
                ["RenderType"] = "TransparentCutout",
                ["IGNOREPROJECTOR"] = "true",
            });

        const string matching = """
            Shader "Test/Tags"
            {
                SubShader
                {
                    Tags { "Queue" = "AlphaTest" "RenderType" = "TransparentCutout" "IgnoreProjector" = "True" }
                    Pass { CGPROGRAM ENDCG }
                }
            }
            """;
        const string mismatched = """
            Shader "Test/Tags"
            {
                SubShader
                {
                    Tags { "Queue" = "Geometry" "RenderType" = "Opaque" }
                    Pass { CGPROGRAM ENDCG }
                }
            }
            """;

        Assert.Empty(Validate(matching, contract));
        var errs = Validate(mismatched, contract);
        Assert.Equal(3, errs.Count);
        Assert.Contains(errs, e => e.Contains("Queue", StringComparison.Ordinal));
        Assert.Contains(errs, e => e.Contains("RenderType", StringComparison.Ordinal));
        Assert.Contains(errs, e => e.Contains("IgnoreProjector", StringComparison.Ordinal));
    }

    [Fact]
    public void ContractPassStateRoundTripsCamelCaseJsonFromDenoContractFormat()
    {
        const string denoJson = """
            {
              "name": "UI/AlwaysOnTop",
              "subShaderTags": {
                "QUEUE": "Transparent",
                "RenderType": "Transparent"
              },
              "properties": [],
              "passes": [
                {
                  "index": 0,
                  "type": "Normal",
                  "tags": {},
                  "state": {
                    "cull": { "val": 0 },
                    "zWrite": { "val": 0 },
                    "zTest": { "val": 0 },
                    "blend": {
                      "srcBlend": { "val": 5 },
                      "destBlend": { "val": 10 },
                      "srcBlendAlpha": { "val": 5 },
                      "destBlendAlpha": { "val": 10 },
                      "blendOp": { "val": 0 },
                      "blendOpAlpha": { "val": 0 },
                      "colorMask": { "val": 15, "name": "_ColorMask" }
                    },
                    "offsetFactor": { "val": 0 },
                    "offsetUnits": { "val": 0 },
                    "alphaToMask": { "val": 0 },
                    "stencil": {
                      "ref": { "val": 0, "name": "_Stencil" },
                      "readMask": { "val": 255 },
                      "writeMask": { "val": 255 },
                      "comp": { "val": 8 },
                      "pass": { "val": 0 },
                      "fail": { "val": 0 },
                      "zFail": { "val": 0 }
                    }
                  },
                  "variants": []
                }
              ]
            }
            """;

        var parsed = JsonSerializer.Deserialize<ShaderContractDocument>(denoJson, ReadJsonOptions);
        Assert.NotNull(parsed);
        Assert.NotNull(parsed.SubShaderTags);
        Assert.Equal("Transparent", parsed.SubShaderTags["QUEUE"]);

        var state = parsed.Passes[0].State;
        Assert.NotNull(state);
        Assert.Equal(0, state.ZTest!.Val);
        Assert.Null(state.ZTest.Name);
        Assert.Equal("_ColorMask", state.Blend!.ColorMask!.Name);
        Assert.Equal("_Stencil", state.Stencil!.Ref!.Name);

        // Verify re-serialization (as performed by UnityShaderCheckService `with` cloning) preserves State.
        var cloned = parsed with { Passes = [parsed.Passes[0] with { Variants = [] }] };
        var reserialized = JsonSerializer.Deserialize<ShaderContractDocument>(
            JsonSerializer.Serialize(cloned, WriteJsonOptions),
            ReadJsonOptions);
        Assert.NotNull(reserialized);
        Assert.Equal(0, reserialized.Passes[0].State!.ZTest!.Val);
        Assert.Equal("_ColorMask", reserialized.Passes[0].State!.Blend!.ColorMask!.Name);
        Assert.Equal("Transparent", reserialized.SubShaderTags!["QUEUE"]);
    }

    [Fact]
    public void AlphaTestSurfaceShaderSetsColorMaskRgbOnForwardPassesOnlyAndKeepAlphaPreservesRgba()
    {
        var alphaTestContract = new ShaderContractDocument(
            "Test/AlphaTestSurf",
            [],
            [
                new ShaderContractPass(0, "Normal", null, new Dictionary<string, string> { ["LIGHTMODE"] = "FORWARDBASE" }, [],
                    DefaultPassState(
                        blend: new ShaderContractBlendState(Lit(1), Lit(0), Lit(1), Lit(0), Lit(0), Lit(0), Lit(14)))),
                new ShaderContractPass(1, "Normal", null, new Dictionary<string, string> { ["LIGHTMODE"] = "FORWARDADD" }, [],
                    DefaultPassState(
                        zWrite: Lit(0),
                        blend: new ShaderContractBlendState(Lit(1), Lit(1), Lit(1), Lit(1), Lit(0), Lit(0), Lit(14)))),
                new ShaderContractPass(2, "Normal", null, new Dictionary<string, string> { ["LIGHTMODE"] = "DEFERRED" }, [],
                    DefaultPassState()),
                new ShaderContractPass(3, "Normal", null, new Dictionary<string, string> { ["LIGHTMODE"] = "META" }, [],
                    DefaultPassState(cull: Lit(0))),
            ]);

        const string alphaTestShader = """
            Shader "Test/AlphaTestSurf"
            {
                SubShader
                {
                    CGPROGRAM
                    #pragma surface surf Human alphatest:_Cutout
                    ENDCG
                }
            }
            """;

        const string alphaTestKeepAlphaShader = """
            Shader "Test/AlphaTestSurf"
            {
                SubShader
                {
                    CGPROGRAM
                    #pragma surface surf Human alphatest:_Cutout keepalpha
                    ENDCG
                }
            }
            """;

        Assert.Empty(Validate(alphaTestShader, alphaTestContract));

        // keepalpha must preserve ColorMask RGBA (15) on ForwardBase/ForwardAdd, so it must fail the RGB (14) contract
        // and pass an RGBA (15) contract.
        var keepAlphaOnRgbContractErrs = Validate(alphaTestKeepAlphaShader, alphaTestContract);
        Assert.Equal(2, keepAlphaOnRgbContractErrs.Count);
        Assert.All(keepAlphaOnRgbContractErrs, e => Assert.Contains("ColorMask", e, StringComparison.Ordinal));

        var rgbaContract = new ShaderContractDocument(
            "Test/AlphaTestSurf",
            [],
            [
                new ShaderContractPass(0, "Normal", null, new Dictionary<string, string> { ["LIGHTMODE"] = "FORWARDBASE" }, [],
                    DefaultPassState()),
                new ShaderContractPass(1, "Normal", null, new Dictionary<string, string> { ["LIGHTMODE"] = "FORWARDADD" }, [],
                    DefaultPassState(
                        zWrite: Lit(0),
                        blend: new ShaderContractBlendState(Lit(1), Lit(1), Lit(1), Lit(1), Lit(0), Lit(0), Lit(15)))),
                new ShaderContractPass(2, "Normal", null, new Dictionary<string, string> { ["LIGHTMODE"] = "DEFERRED" }, [],
                    DefaultPassState()),
                new ShaderContractPass(3, "Normal", null, new Dictionary<string, string> { ["LIGHTMODE"] = "META" }, [],
                    DefaultPassState(cull: Lit(0))),
            ]);
        Assert.Empty(Validate(alphaTestKeepAlphaShader, rgbaContract));

        // Opaque custom lighting model without alphatest: also keeps RGBA (15).
        const string opaqueCustomLighting = """
            Shader "Test/AlphaTestSurf"
            {
                SubShader
                {
                    CGPROGRAM
                    #pragma surface surf ClothStandard
                    ENDCG
                }
            }
            """;
        Assert.Empty(Validate(opaqueCustomLighting, rgbaContract));

        // decal:add sets Blend One One + ZWrite Off without ColorMask RGB (stays RGBA = 15).
        var decalAddContract = new ShaderContractDocument(
            "Test/DecalAddSurf",
            [],
            [
                new ShaderContractPass(0, "Normal", null, new Dictionary<string, string> { ["LIGHTMODE"] = "FORWARDBASE" }, [],
                    DefaultPassState(
                        zWrite: Lit(0),
                        blend: new ShaderContractBlendState(Lit(1), Lit(1), Lit(1), Lit(1), Lit(0), Lit(0), Lit(15)))),
                new ShaderContractPass(1, "Normal", null, new Dictionary<string, string> { ["LIGHTMODE"] = "FORWARDADD" }, [],
                    DefaultPassState(
                        zWrite: Lit(0),
                        blend: new ShaderContractBlendState(Lit(1), Lit(1), Lit(1), Lit(1), Lit(0), Lit(0), Lit(15)))),
            ]);
        const string decalAddShader = """
            Shader "Test/DecalAddSurf"
            {
                SubShader
                {
                    CGPROGRAM
                    #pragma surface surf Lambert decal:add
                    ENDCG
                }
            }
            """;
        Assert.Empty(Validate(decalAddShader, decalAddContract));
    }

    [Fact]
    public void SurfaceShaderMissingGrabPassOrUsePassReportsKindMismatch()
    {
        var contract = new ShaderContractDocument(
            "Test/SurfGrab",
            [],
            [
                new ShaderContractPass(0, "GrabPass", null, null, []),
                new ShaderContractPass(1, "Normal", null, new Dictionary<string, string> { ["LIGHTMODE"] = "FORWARDBASE" }, [], DefaultPassState()),
                new ShaderContractPass(2, "UsePass", "Standard/SHADOWCASTER", null, []),
            ]);

        const string missingGrabAndUse = """
            Shader "Test/SurfGrab"
            {
                SubShader
                {
                    CGPROGRAM
                    #pragma surface surf Standard
                    ENDCG
                }
            }
            """;

        var errs = Validate(missingGrabAndUse, contract);
        Assert.Equal(2, errs.Count);
        Assert.Contains(errs, e => e.Contains("Pass 0", StringComparison.Ordinal) && e.Contains("GrabPass", StringComparison.Ordinal));
        Assert.Contains(errs, e => e.Contains("Pass 2", StringComparison.Ordinal) && e.Contains("UsePass", StringComparison.Ordinal));
    }

    [Fact]
    public void TwoSidedStencilFrontBackOpsDoNotCorruptUnifiedStencilOp()
    {
        var contract = new ShaderContractDocument(
            "Test/TwoSidedStencil",
            [],
            [
                new ShaderContractPass(0, "Normal", null, new Dictionary<string, string>(), [],
                    DefaultPassState(
                        stencil: new ShaderContractStencilState(
                            Ref: Lit(1),
                            ReadMask: Lit(255),
                            WriteMask: Lit(255),
                            Comp: Lit(8), // Always (unified m_StencilOp stays default when only Front/Back are set)
                            Pass: Lit(0),
                            Fail: Lit(0),
                            ZFail: Lit(0)))),
            ]);

        const string twoSidedShader = """
            Shader "Test/TwoSidedStencil"
            {
                SubShader
                {
                    Pass
                    {
                        Stencil
                        {
                            Ref 1
                            CompFront Equal
                            PassFront Replace
                            FailFront Zero
                            ZFailFront IncrSat
                            CompBack NotEqual
                            PassBack Invert
                        }
                        CGPROGRAM
                        ENDCG
                    }
                }
            }
            """;

        Assert.Empty(Validate(twoSidedShader, contract));
    }

    [Fact]
    public void QueueTagOperatorWhitespaceCommentTokenSeparationAndContinuedSurfacePragmaWork()
    {
        var contract = new ShaderContractDocument(
            "Test/Polish",
            [],
            [
                new ShaderContractPass(0, "Normal", null, new Dictionary<string, string> { ["LIGHTMODE"] = "FORWARDBASE" }, [],
                    DefaultPassState(
                        cull: Lit(0),
                        zWrite: Lit(0),
                        blend: new ShaderContractBlendState(Lit(5), Lit(10), Lit(5), Lit(10), Lit(21), Lit(35), Lit(14)))),
            ],
            SubShaderTags: new Dictionary<string, string>
            {
                ["QUEUE"] = "Transparent+1",
            });

        const string validShader = """
            Shader "Test/Polish"
            {
                SubShader
                {
                    Tags { "Queue" = "Transparent + 1" }
                    Cull/*inline comment*/Off
                    BlendOp Multiply, HSLLuminosity
                    CGPROGRAM
                    #  pragma surface surf Lambert \
                        alpha:fade
                    ENDCG
                }
            }
            """;

        Assert.Empty(Validate(validShader, contract));

        // Verify BlendOp error formatting covers extended blend ops (e.g. Multiply=21, HSLLuminosity=35).
        const string wrongBlendOp = """
            Shader "Test/Polish"
            {
                SubShader
                {
                    Tags { "Queue" = "Transparent + 1" }
                    Cull/*inline comment*/Off
                    BlendOp Add
                    CGPROGRAM
                    # pragma surface surf Lambert \
                        alpha:fade
                    ENDCG
                }
            }
            """;

        var errs = Validate(wrongBlendOp, contract);
        var err = Assert.Single(errs);
        Assert.Contains("Multiply", err, StringComparison.Ordinal);
        Assert.Contains("HSLLuminosity", err, StringComparison.Ordinal);
    }
}
