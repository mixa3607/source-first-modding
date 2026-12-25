namespace Sfm.ShaderVerifier.Validation.ShaderLab;

internal sealed class MutablePassState
{
    public ParsedStateValue? Cull { get; set; }
    public ParsedStateValue? ZWrite { get; set; }
    public ParsedStateValue? ZTest { get; set; }
    public ParsedStateValue? SrcBlend { get; set; }
    public ParsedStateValue? DestBlend { get; set; }
    public ParsedStateValue? SrcBlendAlpha { get; set; }
    public ParsedStateValue? DestBlendAlpha { get; set; }
    public ParsedStateValue? BlendOp { get; set; }
    public ParsedStateValue? BlendOpAlpha { get; set; }
    public ParsedStateValue? ColorMask { get; set; }
    public ParsedStateValue? OffsetFactor { get; set; }
    public ParsedStateValue? OffsetUnits { get; set; }
    public ParsedStateValue? AlphaToMask { get; set; }
    public ParsedStateValue? StencilRef { get; set; }
    public ParsedStateValue? StencilReadMask { get; set; }
    public ParsedStateValue? StencilWriteMask { get; set; }
    public ParsedStateValue? StencilComp { get; set; }
    public ParsedStateValue? StencilPass { get; set; }
    public ParsedStateValue? StencilFail { get; set; }
    public ParsedStateValue? StencilZFail { get; set; }

    public MutablePassState Clone() => new()
    {
        Cull = Cull,
        ZWrite = ZWrite,
        ZTest = ZTest,
        SrcBlend = SrcBlend,
        DestBlend = DestBlend,
        SrcBlendAlpha = SrcBlendAlpha,
        DestBlendAlpha = DestBlendAlpha,
        BlendOp = BlendOp,
        BlendOpAlpha = BlendOpAlpha,
        ColorMask = ColorMask,
        OffsetFactor = OffsetFactor,
        OffsetUnits = OffsetUnits,
        AlphaToMask = AlphaToMask,
        StencilRef = StencilRef,
        StencilReadMask = StencilReadMask,
        StencilWriteMask = StencilWriteMask,
        StencilComp = StencilComp,
        StencilPass = StencilPass,
        StencilFail = StencilFail,
        StencilZFail = StencilZFail,
    };

    public void ApplyOverrides(MutablePassState other)
    {
        if (other.Cull is not null) Cull = other.Cull;
        if (other.ZWrite is not null) ZWrite = other.ZWrite;
        if (other.ZTest is not null) ZTest = other.ZTest;
        if (other.SrcBlend is not null) SrcBlend = other.SrcBlend;
        if (other.DestBlend is not null) DestBlend = other.DestBlend;
        if (other.SrcBlendAlpha is not null) SrcBlendAlpha = other.SrcBlendAlpha;
        if (other.DestBlendAlpha is not null) DestBlendAlpha = other.DestBlendAlpha;
        if (other.BlendOp is not null) BlendOp = other.BlendOp;
        if (other.BlendOpAlpha is not null) BlendOpAlpha = other.BlendOpAlpha;
        if (other.ColorMask is not null) ColorMask = other.ColorMask;
        if (other.OffsetFactor is not null) OffsetFactor = other.OffsetFactor;
        if (other.OffsetUnits is not null) OffsetUnits = other.OffsetUnits;
        if (other.AlphaToMask is not null) AlphaToMask = other.AlphaToMask;
        if (other.StencilRef is not null) StencilRef = other.StencilRef;
        if (other.StencilReadMask is not null) StencilReadMask = other.StencilReadMask;
        if (other.StencilWriteMask is not null) StencilWriteMask = other.StencilWriteMask;
        if (other.StencilComp is not null) StencilComp = other.StencilComp;
        if (other.StencilPass is not null) StencilPass = other.StencilPass;
        if (other.StencilFail is not null) StencilFail = other.StencilFail;
        if (other.StencilZFail is not null) StencilZFail = other.StencilZFail;
    }
}

internal sealed record SurfacePragmaInfo(
    bool IsAlphaFade,
    bool IsAlphaPremul,
    bool IsAlphaTest,
    bool IsDecalBlend,
    bool IsDecalAdd,
    bool KeepAlpha);

internal static class SurfaceShaderStateModel
{
    internal static SurfacePragmaInfo ParseSurfacePragma(string pragmaArgs)
    {
        var parts = pragmaArgs.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        var model = parts.Length > 1 ? parts[1] : string.Empty;
        var isPbr = model.Equals("Standard", StringComparison.OrdinalIgnoreCase) ||
                    model.Equals("StandardSpecular", StringComparison.OrdinalIgnoreCase);

        var isAlphaFade = false;
        var isAlphaPremul = false;
        var isAlphaTest = false;
        var isDecalBlend = false;
        var isDecalAdd = false;
        var keepAlpha = false;

        for (var i = 2; i < parts.Length; i++)
        {
            var mod = parts[i];
            if (mod.Equals("alpha:premul", StringComparison.OrdinalIgnoreCase))
            {
                isAlphaPremul = true;
            }
            else if (mod.Equals("alpha:fade", StringComparison.OrdinalIgnoreCase) ||
                     mod.Equals("alpha:blend", StringComparison.OrdinalIgnoreCase))
            {
                isAlphaFade = true;
            }
            else if (mod.Equals("alpha", StringComparison.OrdinalIgnoreCase) ||
                     mod.Equals("alpha:auto", StringComparison.OrdinalIgnoreCase))
            {
                if (isPbr)
                    isAlphaPremul = true;
                else
                    isAlphaFade = true;
            }
            else if (mod.StartsWith("alphatest:", StringComparison.OrdinalIgnoreCase))
            {
                isAlphaTest = true;
            }
            else if (mod.Equals("decal:blend", StringComparison.OrdinalIgnoreCase))
            {
                isDecalBlend = true;
            }
            else if (mod.Equals("decal:add", StringComparison.OrdinalIgnoreCase))
            {
                isDecalAdd = true;
            }
            else if (mod.Equals("keepalpha", StringComparison.OrdinalIgnoreCase))
            {
                keepAlpha = true;
            }
        }

        return new SurfacePragmaInfo(isAlphaFade, isAlphaPremul, isAlphaTest, isDecalBlend, isDecalAdd, keepAlpha);
    }

    internal static MutablePassState DerivePassState(
        MutablePassState subShaderState,
        SurfacePragmaInfo pragma,
        string lightMode)
    {
        var eff = subShaderState.Clone();
        var lm = lightMode.ToUpperInvariant();
        var hasExplicitSubShaderColorMask = subShaderState.ColorMask is not null;

        // Unity's surface shader compiler emits blend/alpha state per blendMode:
        // - alpha / alpha:fade / alpha:premul (blendMode=1): SubShader-level ZWrite Off + (!keepalpha => ColorMask RGB),
        //   plus per-pass Blend on ForwardBase/ForwardAdd.
        // - alphatest:<var> (blendMode=2): (!keepalpha => ColorMask RGB) on ForwardBase/ForwardAdd only.
        // - decal:add (blendMode=3): Blend One One + ZWrite Off on ForwardBase/ForwardAdd (no ColorMask RGB).
        // - decal:blend (blendMode=4): (!keepalpha => ColorMask RGB) + ZWrite Off + Blend on ForwardBase/ForwardAdd only.
        if (lm == "FORWARDBASE")
        {
            if (pragma.IsAlphaFade || pragma.IsDecalBlend)
            {
                eff.ZWrite = ParsedStateValue.Literal(0);
                eff.SrcBlend = ParsedStateValue.Literal(5); // SrcAlpha
                eff.DestBlend = ParsedStateValue.Literal(10); // OneMinusSrcAlpha
                eff.SrcBlendAlpha = ParsedStateValue.Literal(5);
                eff.DestBlendAlpha = ParsedStateValue.Literal(10);
                if (!hasExplicitSubShaderColorMask && !pragma.KeepAlpha)
                    eff.ColorMask = ParsedStateValue.Literal(14); // RGB
            }
            else if (pragma.IsAlphaPremul)
            {
                eff.ZWrite = ParsedStateValue.Literal(0);
                eff.SrcBlend = ParsedStateValue.Literal(1); // One
                eff.DestBlend = ParsedStateValue.Literal(10); // OneMinusSrcAlpha
                eff.SrcBlendAlpha = ParsedStateValue.Literal(1);
                eff.DestBlendAlpha = ParsedStateValue.Literal(10);
                if (!hasExplicitSubShaderColorMask && !pragma.KeepAlpha)
                    eff.ColorMask = ParsedStateValue.Literal(14); // RGB
            }
            else if (pragma.IsDecalAdd)
            {
                eff.ZWrite = ParsedStateValue.Literal(0);
                eff.SrcBlend = ParsedStateValue.Literal(1); // One
                eff.DestBlend = ParsedStateValue.Literal(1); // One
                eff.SrcBlendAlpha = ParsedStateValue.Literal(1);
                eff.DestBlendAlpha = ParsedStateValue.Literal(1);
            }
            else if (pragma.IsAlphaTest)
            {
                if (!hasExplicitSubShaderColorMask && !pragma.KeepAlpha)
                    eff.ColorMask = ParsedStateValue.Literal(14); // RGB
            }
        }
        else if (lm == "FORWARDADD")
        {
            eff.ZWrite = ParsedStateValue.Literal(0);
            if (pragma.IsAlphaFade || pragma.IsDecalBlend)
            {
                eff.SrcBlend = ParsedStateValue.Literal(5); // SrcAlpha
                eff.DestBlend = ParsedStateValue.Literal(1); // One
                eff.SrcBlendAlpha = ParsedStateValue.Literal(5);
                eff.DestBlendAlpha = ParsedStateValue.Literal(1);
                if (!hasExplicitSubShaderColorMask && !pragma.KeepAlpha)
                    eff.ColorMask = ParsedStateValue.Literal(14); // RGB
            }
            else
            {
                eff.SrcBlend = ParsedStateValue.Literal(1); // One
                eff.DestBlend = ParsedStateValue.Literal(1); // One
                eff.SrcBlendAlpha = ParsedStateValue.Literal(1);
                eff.DestBlendAlpha = ParsedStateValue.Literal(1);
                if ((pragma.IsAlphaPremul || pragma.IsAlphaTest) && !hasExplicitSubShaderColorMask && !pragma.KeepAlpha)
                    eff.ColorMask = ParsedStateValue.Literal(14); // RGB
            }
        }
        else if (lm == "META")
        {
            eff.Cull = ParsedStateValue.Literal(0); // Cull Off
            if (pragma.IsAlphaFade || pragma.IsAlphaPremul)
            {
                eff.ZWrite = ParsedStateValue.Literal(0);
                if (!hasExplicitSubShaderColorMask && !pragma.KeepAlpha)
                    eff.ColorMask = ParsedStateValue.Literal(14); // RGB
            }
        }
        else if (lm == "SHADOWCASTER")
        {
            if ((pragma.IsAlphaFade || pragma.IsAlphaPremul) && !hasExplicitSubShaderColorMask && !pragma.KeepAlpha)
                eff.ColorMask = ParsedStateValue.Literal(14); // RGB inherited from SubShader
        }
        else if (pragma.IsAlphaFade || pragma.IsAlphaPremul)
        {
            eff.ZWrite = ParsedStateValue.Literal(0);
            if (!hasExplicitSubShaderColorMask && !pragma.KeepAlpha)
                eff.ColorMask = ParsedStateValue.Literal(14); // RGB inherited from SubShader
        }

        return eff;
    }
}
