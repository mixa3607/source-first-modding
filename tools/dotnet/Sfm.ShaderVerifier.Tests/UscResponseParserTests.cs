using System.Buffers.Binary;
using Sfm.UnityShaderCompiler;
using Xunit;

namespace Sfm.ShaderVerifier.Tests;

public sealed class UscResponseParserTests
{
    [Fact]
    public void BuildPlatformKeywordsAppliesColorSpaceAndLightmapDefaults()
    {
        var legacyDefault = UscResponseParser.BuildPlatformKeywords(gammaColorSpace: false, lightmapEncoding: null, defaultRgbM: true);
        Assert.Contains("UNITY_LIGHTMAP_RGBM_ENCODING", legacyDefault);
        Assert.DoesNotContain("UNITY_COLORSPACE_GAMMA", legacyDefault);

        var modernGammaDldr = UscResponseParser.BuildPlatformKeywords(gammaColorSpace: true, lightmapEncoding: "dldr", defaultRgbM: false);
        Assert.Contains("UNITY_COLORSPACE_GAMMA", modernGammaDldr);
        Assert.Contains("UNITY_LIGHTMAP_DLDR_ENCODING", modernGammaDldr);

        var modernDefault = UscResponseParser.BuildPlatformKeywords(gammaColorSpace: false, lightmapEncoding: null, defaultRgbM: false);
        Assert.Contains("UNITY_LIGHTMAP_FULL_HDR", modernDefault);
    }

    [Fact]
    public void ParseBindingLineAssemblesConstantBuffersSlotsAndTextures()
    {
        var bindings = new CompiledStageBindings();
        ShaderCbLayout? currentCb = null;

        UscResponseParser.ParseBindingLine("cb: $Globals 64", "cb:", bindings, ref currentCb);
        UscResponseParser.ParseBindingLine("const: _Color 16 0 0 1 4 0", "const:", bindings, ref currentCb);
        UscResponseParser.ParseBindingLine("const: unity_ObjectToWorld 32 0 1 4 4 0", "const:", bindings, ref currentCb);
        UscResponseParser.ParseBindingLine("cbbind: $Globals 0", "cbbind:", bindings, ref currentCb);
        UscResponseParser.ParseBindingLine("cb: $Globals 96", "cb:", bindings, ref currentCb);
        UscResponseParser.ParseBindingLine("texbind: _MainTex 0 1 2 0", "texbind:", bindings, ref currentCb);

        Assert.True(bindings.ConstantBuffers.TryGetValue("$Globals", out var cb));
        Assert.Equal(96, cb.Size);
        Assert.Equal(0, cb.Slot);
        Assert.Equal(2, cb.Vars.Count);
        Assert.Equal("_Color", cb.Vars[0].Name);
        Assert.False(cb.Vars[0].IsMatrix);
        Assert.Equal("unity_ObjectToWorld", cb.Vars[1].Name);
        Assert.True(cb.Vars[1].IsMatrix);

        var tex = Assert.Single(bindings.Textures);
        Assert.Equal("_MainTex", tex.Name);
        Assert.Equal(0, tex.TSlot);
        Assert.Equal(1, tex.SSlot);
    }

    [Fact]
    public void ParseBindingLineV6ParsesSixIntBindingTuples()
    {
        var bindings = new CompiledStageBindings();
        ShaderCbLayout? currentCb = null;

        UscResponseParser.ParseBindingLineV6("cb: $Globals 64 2", "cb:", bindings, ref currentCb);
        UscResponseParser.ParseBindingLineV6("const: _Color 16 0 0 1 4 0", "const:", bindings, ref currentCb);
        UscResponseParser.ParseBindingLineV6("cbbind: $Globals 0 3 0 0 0 0", "cbbind:", bindings, ref currentCb);
        UscResponseParser.ParseBindingLineV6("texbind: _MainTex 0 2 0 0 0 0 0 5 0 0 0 0 2 0", "texbind:", bindings, ref currentCb);

        Assert.True(bindings.ConstantBuffers.TryGetValue("$Globals", out var cb));
        Assert.Equal(64, cb.Size);
        Assert.Equal(3, cb.Slot);

        var tex = Assert.Single(bindings.Textures);
        Assert.Equal("_MainTex", tex.Name);
        Assert.Equal(2, tex.TSlot);
        Assert.Equal(5, tex.SSlot);
    }

    [Fact]
    public void ParseErrorLineExtractsLevelAndLineNumber()
    {
        var err = UscResponseParser.ParseErrorLine("err: 2 0 137 0", "syntax error");
        Assert.Equal(2, err.Level);
        Assert.Equal(137, err.Line);
        Assert.Equal("syntax error", err.Message);
    }

    [Fact]
    public void ExtractDxbcStripsLeadingHeaderAndRespectsDeclaredSize()
    {
        var blob = new byte[80];
        "DXBC"u8.CopyTo(blob.AsSpan(12));
        BinaryPrimitives.WriteUInt32LittleEndian(blob.AsSpan(12 + 0x18, 4), 48u);

        var dxbc = UscResponseParser.ExtractDxbc(blob);
        Assert.Equal(48, dxbc.Length);
        Assert.Equal((byte)'D', dxbc[0]);
        Assert.Equal((byte)'C', dxbc[3]);

        Assert.Empty(UscResponseParser.ExtractDxbc("not-dxbc-at-all"u8));
    }
}
