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
    int ArraySize);

public sealed class ShaderCbLayout
{
    public required string Name { get; init; }

    public int Size { get; set; }

    public int Slot { get; set; } = -1;

    public List<ShaderVarBinding> Vars { get; } = [];
}

public sealed record ShaderTexSlot(string Name, int TSlot, int SSlot);

public sealed class CompiledStageBindings
{
    public Dictionary<string, ShaderCbLayout> ConstantBuffers { get; } = new(StringComparer.Ordinal);

    public List<ShaderTexSlot> Textures { get; } = [];
}

[UsedImplicitly(ImplicitUseTargetFlags.WithMembers)]
public sealed record UscSnippet(int Id, string Text);

public sealed record UscError(int Level, int Line, string Message);

public sealed record UscPreprocessResult(List<UscSnippet> Snippets, List<UscError> Errors, bool Ok);

public sealed class UscCompileResult
{
    public bool Ok { get; set; }

    [UsedImplicitly]
    public int GpuProgramType { get; set; }

    public byte[] Dxbc { get; set; } = [];

    public List<string> Errors { get; } = [];

    public CompiledStageBindings Bindings { get; } = new();
}
