using System.Buffers.Binary;
using System.Text;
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
        UscResponseParser.ParseBindingLine("const: _Face 48 1 0 1 1 0", "const:", bindings, ref currentCb);
        UscResponseParser.ParseBindingLine("const: _Mask 52 5 0 1 1 0", "const:", bindings, ref currentCb);
        UscResponseParser.ParseBindingLine("const: unity_ObjectToWorld 32 0 1 4 4 0", "const:", bindings, ref currentCb);
        UscResponseParser.ParseBindingLine("cbbind: $Globals 0", "cbbind:", bindings, ref currentCb);
        UscResponseParser.ParseBindingLine("cb: $Globals 96", "cb:", bindings, ref currentCb);
        UscResponseParser.ParseBindingLine("texbind: _MainTex 0 1 2 0", "texbind:", bindings, ref currentCb);

        Assert.True(bindings.ConstantBuffers.TryGetValue("$Globals", out var cb));
        Assert.Equal(96, cb.Size);
        Assert.Equal(0, cb.Slot);
        Assert.Equal(4, cb.Vars.Count);
        Assert.Equal("_Color", cb.Vars[0].Name);
        Assert.False(cb.Vars[0].IsMatrix);
        Assert.Equal(UscShaderParamType.Float, cb.Vars[0].DataType);
        Assert.Equal("_Face", cb.Vars[1].Name);
        Assert.Equal(UscShaderParamType.Int, cb.Vars[1].DataType);
        Assert.Equal("_Mask", cb.Vars[2].Name);
        Assert.Equal(UscShaderParamType.UInt, cb.Vars[2].DataType);
        Assert.Equal("unity_ObjectToWorld", cb.Vars[3].Name);
        Assert.True(cb.Vars[3].IsMatrix);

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
        UscResponseParser.ParseBindingLineV6("const: _Flag 32 2 0 1 1 0", "const:", bindings, ref currentCb);
        UscResponseParser.ParseBindingLineV6("const: _Short 36 4 0 1 1 0", "const:", bindings, ref currentCb);
        UscResponseParser.ParseBindingLineV6("cbbind: $Globals 0 3 0 0 0 0", "cbbind:", bindings, ref currentCb);
        UscResponseParser.ParseBindingLineV6("texbind: _MainTex 0 2 0 0 0 0 0 5 0 0 0 0 2 0", "texbind:", bindings, ref currentCb);

        Assert.True(bindings.ConstantBuffers.TryGetValue("$Globals", out var cb));
        Assert.Equal(64, cb.Size);
        Assert.Equal(3, cb.Slot);
        Assert.Equal(UscShaderParamType.Bool, cb.Vars[1].DataType);
        Assert.Equal(UscShaderParamType.Short, cb.Vars[2].DataType);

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

    [Theory]
    [InlineData(0, 12, 8)] // 2020.3 / 2023.1 (unversioned modern)
    [InlineData(1, 12, 8)] // 2022.3 / 2023.2
    [InlineData(1, 16, 8)] // 6000.3
    [InlineData(3, 24, 12)] // 6000.7
    public void ExtractComputeBindingsParsesModernBinaryHeaders(int formatVersion, int resTailBytes, int samplerTailBytes)
    {
        const uint dxbcLen = 64u;
        using var ms = new MemoryStream();
        using var bw = new BinaryWriter(ms, Encoding.ASCII, leaveOpen: true);

        if (formatVersion == 0)
        {
            bw.Write(new byte[12]);
            bw.Write(1UL);
        }
        else
        {
            bw.Write(ulong.MaxValue);
            bw.Write((uint)formatVersion);
            bw.Write(new byte[20]);
            bw.Write(1UL);
        }

        // CB pool: 1 CB "$Globals" size 80 with 1 matrix var "_Mat" and 1 int var "_Count"
        bw.Write(1UL);
        WriteUnalignedString(bw, "$Globals");
        bw.Write(80);
        bw.Write(2UL);
        WriteUnalignedString(bw, "_Mat");
        bw.Write(0); // type=Float
        bw.Write(16); // offset
        bw.Write(0); // arraySize
        bw.Write(4); // rows
        bw.Write(4); // cols
        WriteUnalignedString(bw, "_Count");
        bw.Write(1); // type=Int
        bw.Write(0); // offset
        bw.Write(0); // arraySize
        bw.Write(1); // rows
        bw.Write(1); // cols

        // Kernels: 1 kernel "CSMain"
        bw.Write(1UL);
        WriteUnalignedString(bw, "CSMain");

        // cbs: 1
        bw.Write(1UL);
        WriteModernResource(bw, "$Globals", 0, -1, -1, resTailBytes);
        // textures: 1
        bw.Write(1UL);
        WriteModernResource(bw, "_Src", 1, 2, 2, resTailBytes);
        // inBuffers: 1
        bw.Write(1UL);
        WriteModernResource(bw, "_In", 3, -1, -1, resTailBytes);
        // outBuffers: 1
        bw.Write(1UL);
        WriteModernResource(bw, "_Out", 0, -1, 2, resTailBytes);
        // builtinSamplers: 1
        bw.Write(1UL);
        bw.Write(0x55);
        bw.Write(1);
        if (samplerTailBytes > 8)
            bw.Write(new byte[samplerTailBytes - 8]);

        bw.Write((ulong)dxbcLen);
        var dxbc = new byte[dxbcLen];
        "DXBC"u8.CopyTo(dxbc);
        BinaryPrimitives.WriteUInt32LittleEndian(dxbc.AsSpan(0x18, 4), dxbcLen);
        bw.Write(dxbc);

        var bindings = UscResponseParser.ExtractComputeBindings(ms.ToArray());
        Assert.True(bindings.ConstantBuffers.TryGetValue("$Globals", out var cb));
        Assert.Equal(0, cb.Slot);
        Assert.Equal(80, cb.Size);
        Assert.Equal(2, cb.Vars.Count);
        var v = cb.Vars[0];
        Assert.Equal("_Mat", v.Name);
        Assert.True(v.IsMatrix);
        Assert.Equal(4, v.Rows);
        Assert.Equal(4, v.Cols);
        Assert.Equal(UscShaderParamType.Float, v.DataType);
        Assert.Equal("_Count", cb.Vars[1].Name);
        Assert.Equal(UscShaderParamType.Int, cb.Vars[1].DataType);

        var tex = Assert.Single(bindings.Textures);
        Assert.Equal(("_Src", 1, 2), (tex.Name, tex.TSlot, tex.SSlot));
        var buf = Assert.Single(bindings.Buffers);
        Assert.Equal(("_In", 3), (buf.Name, buf.Slot));
        var uav = Assert.Single(bindings.Uavs);
        Assert.Equal(("_Out", 0), (uav.Name, uav.Slot));
        var smp = Assert.Single(bindings.Samplers);
        Assert.Equal((0x55, 1), (smp.InlineFlags, smp.Slot));
    }

    private static void WriteUnalignedString(BinaryWriter bw, string value)
    {
        var bytes = Encoding.ASCII.GetBytes(value);
        bw.Write((uint)bytes.Length);
        bw.Write(bytes);
    }

    private static void WriteModernResource(BinaryWriter bw, string name, int bindPoint, int samplerBindPoint, int texDim, int tailBytes)
    {
        WriteUnalignedString(bw, name);
        WriteUnalignedString(bw, string.Empty);
        if (tailBytes == 24)
        {
            bw.Write(bindPoint);
            bw.Write(0u);
            bw.Write(samplerBindPoint);
            bw.Write(0u);
            bw.Write(texDim);
            bw.Write(1u);
        }
        else
        {
            bw.Write(bindPoint);
            bw.Write(samplerBindPoint);
            bw.Write(texDim);
            if (tailBytes > 12)
                bw.Write(new byte[tailBytes - 12]);
        }
    }
}
