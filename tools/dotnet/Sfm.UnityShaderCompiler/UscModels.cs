using System.Text.Json.Serialization;
using JetBrains.Annotations;

namespace Sfm.UnityShaderCompiler;

public readonly record struct UscVersion(int Major, int Minor, int Build)
{
    public override string ToString() => $"{Major}.{Minor}.{Build}";
}

[UsedImplicitly(ImplicitUseTargetFlags.WithMembers)]
public readonly record struct UscPlatformInfo(int PlatformId, ulong Capabilities, int CompilerVersion);

[UsedImplicitly(ImplicitUseTargetFlags.WithMembers)]
public sealed record UscInitializeResult(uint SupportedPlatformsMask, IReadOnlyList<UscPlatformInfo> Platforms);

public sealed record ShaderVarBinding(
    string Name,
    int Offset,
    bool IsMatrix,
    int Rows,
    int Cols,
    int ArraySize,
    UscShaderParamType? DataType = null);

[UsedImplicitly(ImplicitUseTargetFlags.WithMembers)]
[JsonObjectCreationHandling(JsonObjectCreationHandling.Populate)]
public sealed class ShaderCbLayout
{
    public required string Name { get; init; }

    public int Size { get; set; }

    public int Slot { get; set; } = -1;

    public List<ShaderVarBinding> Vars { get; set; } = [];
}

public sealed record ShaderTexSlot(string Name, int TSlot, int SSlot);

[UsedImplicitly(ImplicitUseTargetFlags.WithMembers)]
public sealed record ShaderBufferSlot(string Name, int Slot, int OrigIndex = -1);

[UsedImplicitly(ImplicitUseTargetFlags.WithMembers)]
public sealed record ShaderUavSlot(string Name, int Slot, int OrigIndex = -1);

[UsedImplicitly(ImplicitUseTargetFlags.WithMembers)]
public sealed record ShaderSamplerSlot(int InlineFlags, int Slot);

[UsedImplicitly(ImplicitUseTargetFlags.WithMembers)]
[JsonObjectCreationHandling(JsonObjectCreationHandling.Populate)]
public sealed class CompiledStageBindings
{
    public Dictionary<string, ShaderCbLayout> ConstantBuffers { get; set; } = new(StringComparer.Ordinal);

    public List<ShaderTexSlot> Textures { get; set; } = [];

    public List<ShaderBufferSlot> Buffers { get; set; } = [];

    public List<ShaderUavSlot> Uavs { get; set; } = [];

    public List<ShaderSamplerSlot> Samplers { get; set; } = [];
}

[UsedImplicitly(ImplicitUseTargetFlags.WithMembers)]
public sealed record UscSnippet(
    int Id,
    string Text,
    int ProgramMask = 0,
    ulong CompileFlags = 0,
    UscSourceLanguage SourceLanguage = UscSourceLanguage.Cg,
    int StartLine = 0,
    int HardwareTierVariantsMask = 0,
    ulong BaseRequirements = 0,
    IReadOnlyDictionary<string, ulong>? OverrideRequirements = null)
{
    public bool HasStage(UscShaderStage stage) =>
        ProgramMask == 0 || (ProgramMask & (1 << (int)stage)) != 0;

    public ulong ResolveRequirements(IReadOnlyList<string>? keywords)
    {
        var requirements = BaseRequirements;
        if (keywords is null || OverrideRequirements is null || OverrideRequirements.Count == 0)
            return requirements;

        foreach (var kw in keywords)
        {
            if (OverrideRequirements.TryGetValue(kw, out var overrideRequirement))
                requirements |= overrideRequirement;
        }

        return requirements;
    }

    public ulong ResolveRequirements(IReadOnlyList<string>? platformKeywords, IReadOnlyList<string>? userKeywords) =>
        ResolveRequirements(platformKeywords) | ResolveRequirements(userKeywords);
}

public sealed record UscError(int Level, int Line, string Message);

public sealed record UscPreprocessResult(List<UscSnippet> Snippets, List<UscError> Errors, bool Ok);

[UsedImplicitly(ImplicitUseTargetFlags.WithMembers)]
public sealed class UscCompileResult
{
    public bool Ok { get; set; }

    public int GpuProgramType { get; set; }

    public byte[] Dxbc { get; set; } = [];

    public List<string> Errors { get; set; } = [];

    public CompiledStageBindings Bindings { get; set; } = new();
}

[UsedImplicitly(ImplicitUseTargetFlags.WithMembers)]
public sealed record UscComputeKernelInfo(
    string Name,
    IReadOnlyDictionary<string, string> Macros);

[UsedImplicitly(ImplicitUseTargetFlags.WithMembers)]
public sealed record UscPreprocessComputeResult(
    List<UscComputeKernelInfo> Kernels,
    string PreprocessedSource,
    ulong BaseRequirements,
    Dictionary<string, ulong> OverrideRequirements,
    List<string> GlobalKeywordGroups,
    List<string> LocalKeywordGroups,
    List<UscError> Errors,
    bool Ok,
    bool Supported = true,
    uint SupportedApisMask = 0,
    uint ForceDxc = 0,
    uint ForceFxc = 0,
    ulong CompileFlags = 0)
{
    public ulong ResolveRequirements(IReadOnlyList<string>? keywords)
    {
        var requirements = BaseRequirements;
        if (keywords is null || OverrideRequirements.Count == 0)
            return requirements;

        foreach (var kw in keywords)
        {
            if (OverrideRequirements.TryGetValue(kw, out var overrideRequirement))
                requirements |= overrideRequirement;
        }

        return requirements;
    }

    public ulong ResolveRequirements(IReadOnlyList<string>? platformKeywords, IReadOnlyList<string>? userKeywords) =>
        ResolveRequirements(platformKeywords) | ResolveRequirements(userKeywords);
}

[UsedImplicitly(ImplicitUseTargetFlags.WithMembers)]
public sealed class UscCompileComputeResult
{
    public bool Ok { get; set; }

    public byte[] RawBlob { get; set; } = [];

    public byte[] Dxbc { get; set; } = [];

    public uint[]? ThreadGroupSize { get; set; }

    public CompiledStageBindings Bindings { get; set; } = new();

    public List<string> Errors { get; set; } = [];
}
