using JetBrains.Annotations;

namespace Sfm.UnityShaderCompiler;

[UsedImplicitly(ImplicitUseTargetFlags.WithMembers)]
public enum UscPlatform
{
    OpenGl = 0,
    D3D9 = 1,
    Xbox360 = 2,
    Ps3 = 3,
    D3D11 = 4,
    Gles = 5,
    GlesDesktop = 6,
    Flash = 7,
    D3D11_9x = 8,
    Gles3 = 9,
    Psp2 = 10,
    Ps4 = 11,
    XboxOne = 12,
    Psm = 13,
    Metal = 14,
    GlCore = 15,
    N3ds = 16,
    WiiU = 17,
    Vulkan = 18,
    Switch = 19,
    XboxOneD3D12 = 20,
    GameCoreXboxOne = 21,
    GameCoreScarlett = 22,
    Ps5Cggc = 23,
    Ps5Nggc = 24,
    GameCore = 25,
    WebGpu = 26,
    Switch2 = 27,
    D3D12 = 28,
}

[UsedImplicitly(ImplicitUseTargetFlags.WithMembers)]
public enum UscShaderStage
{
    Vertex = 0,
    Fragment = 1,
    Hull = 2,
    Domain = 3,
    Geometry = 4,
    Surface = 5,
    RayTracing = 6,
}

[UsedImplicitly(ImplicitUseTargetFlags.WithMembers)]
public enum UscSourceLanguage
{
    Cg = 0,
    Glsl = 1,
    Metal = 2,
    Hlsl = 3,
}

[UsedImplicitly(ImplicitUseTargetFlags.WithMembers)]
public enum UscErrorSeverity
{
    Info = 0,
    Warning = 1,
    Error = 2,
}

[UsedImplicitly(ImplicitUseTargetFlags.WithMembers)]
public enum UscToolchain : uint
{
    Default = 0,
    Dxc = 2,
}

[UsedImplicitly(ImplicitUseTargetFlags.WithMembers)]
public enum UscGraphicsTier
{
    Tier1 = 0,
    Tier2 = 1,
    Tier3 = 2,
}

/// <summary>
/// Matches Unity's serialized <c>ShaderParamType</c> enum emitted in both AssetRipper shader/compute
/// parameter metadata (<c>m_Type</c>) and <c>UnityShaderCompiler</c> <c>const:</c> / compute blob headers.
/// </summary>
[UsedImplicitly(ImplicitUseTargetFlags.WithMembers)]
public enum UscShaderParamType
{
    Float = 0,
    Int = 1,
    Bool = 2,
    Half = 3,
    Short = 4,
    UInt = 5,
}

[Flags]
[UsedImplicitly(ImplicitUseTargetFlags.WithMembers)]
public enum UscShaderRequirements : ulong
{
    None = 0,
    Base = 1UL << 0,
    Interpolators10 = 1UL << 1,
    Interpolators32 = 1UL << 2,
    Mrt4 = 1UL << 3,
    Mrt8 = 1UL << 4,
    Derivatives = 1UL << 5,
    SampleLod = 1UL << 6,
    FragCoord = 1UL << 7,
    Interpolators15 = 1UL << 9,
    Integers = Interpolators15,
    Tex2DArray = 1UL << 10,
    Instancing = 1UL << 11,
    Geometry = 1UL << 12,
    CubeArray = 1UL << 13,
    Compute = 1UL << 14,
    RandomWrite = 1UL << 15,
    Uav = RandomWrite,
    TessHw = 1UL << 16,
    Tessellation = 1UL << 17,
    SparseTex = 1UL << 18,
    FramebufferFetch = 1UL << 19,
    MsaaTex = 1UL << 20,
    SetRtArrayIndexFromAnyShader = 1UL << 21,
    WaveBasic = 1UL << 22,
    WaveVote = 1UL << 23,
    WaveBallot = 1UL << 24,
    WaveMath = 1UL << 25,
    WaveMultiPrefix = 1UL << 26,
    QuadShuffle = 1UL << 27,
    Int64 = 1UL << 28,
    Native16Bit = 1UL << 29,
    Barycentrics = 1UL << 30,
    Dxc = 1UL << 31,
    Int64BufferAtomics = 1UL << 32,
    Int64GroupSharedAtomics = 1UL << 33,
    WaveShuffle = 1UL << 34,
    InlineRayTracing = 1UL << 35,
    MultiDrawIndirect = 1UL << 36,

    Target20 = 0x000001UL,
    Target25 = 0x000021UL,
    Target30 = 0x0000E3UL,
    Target35 = 0x000FEBUL,
    Target40 = 0x001FEBUL,
    Target45 = 0x10CFEBUL,
    Target46 = 0x131FEBUL,
    Target50 = 0x13DFEBUL,
}

internal static class UscWireMagic
{
    /// <summary>Protocol date 2015-08-07 (201508070): ASCII-framed u32 length wire format (Unity 2017 era).</summary>
    public const uint AsciiV1 = 0x0C02C4E6u;

    /// <summary>Protocol date 2021-01-22 (202101220): binary typed u64 length wire format (Unity 2021+ / 2022 / 6000).</summary>
    public const uint BinaryV2 = 0x0C0BD1E4u;
}
