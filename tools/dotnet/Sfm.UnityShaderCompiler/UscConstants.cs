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

internal static class UscWireMagic
{
    /// <summary>Protocol date 2015-08-07 (201508070): ASCII-framed u32 length wire format (Unity 2017 era).</summary>
    public const uint AsciiV1 = 0x0C02C4E6u;

    /// <summary>Protocol date 2021-01-22 (202101220): binary typed u64 length wire format (Unity 2021+ / 2022 / 6000).</summary>
    public const uint BinaryV2 = 0x0C0BD1E4u;
}
