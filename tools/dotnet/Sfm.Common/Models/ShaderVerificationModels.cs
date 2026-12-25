using System.Text.Json.Serialization;
using JetBrains.Annotations;

namespace Sfm.Common.Models;

[UsedImplicitly(ImplicitUseTargetFlags.WithMembers)]
public sealed record ShaderContractProperty
{
    public ShaderContractProperty(string name, int type, double[]? def = null)
    {
        Name = name;
        Type = type;
        Def = def ?? [];
    }

    public string Name { get; init; }

    public int Type { get; init; }

    public double[] Def { get; init; }
}

[UsedImplicitly(ImplicitUseTargetFlags.WithMembers)]
public sealed record ShaderCbBinding(string Name, int CbSlot);

[UsedImplicitly(ImplicitUseTargetFlags.WithMembers)]
public sealed record ShaderBufferField(
    string Name,
    int Offset,
    int Rows,
    int Cols,
    int ArraySize,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    string? Reg = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    int? Type = null);

[UsedImplicitly(ImplicitUseTargetFlags.WithMembers)]
public sealed record ShaderConstantBuffer(
    string Name,
    int Size,
    List<ShaderBufferField>? Fields,
    List<ShaderBufferField>? Matrices);

[UsedImplicitly(ImplicitUseTargetFlags.WithMembers)]
public sealed record ShaderTextureBinding(
    string Name,
    int TSlot,
    int SSlot,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    int? BindPoint = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    int? SamplerBindPoint = null);

[UsedImplicitly(ImplicitUseTargetFlags.WithMembers)]
public sealed record ShaderSlotBinding(
    string Name,
    int Slot,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    int? BindPoint = null);

[UsedImplicitly(ImplicitUseTargetFlags.WithMembers)]
public sealed record ShaderStageParams(
    List<ShaderCbBinding>? CbBindings,
    List<ShaderConstantBuffer>? ConstantBuffers,
    List<ShaderTextureBinding>? Textures,
    List<ShaderSlotBinding>? Buffers = null,
    List<ShaderSlotBinding>? Uavs = null);

[UsedImplicitly(ImplicitUseTargetFlags.WithMembers)]
public sealed record ShaderContractVariant(
    string Tag,
    List<string> Keywords,
    string VsDxbc,
    string PsDxbc,
    ShaderStageParams? VsParams,
    ShaderStageParams? PsParams,
    string? GsDxbc = null,
    ShaderStageParams? GsParams = null,
    string? HsDxbc = null,
    ShaderStageParams? HsParams = null,
    string? DsDxbc = null,
    ShaderStageParams? DsParams = null);

[UsedImplicitly(ImplicitUseTargetFlags.WithMembers)]
public sealed record ShaderStateValue(
    double Val,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    string? Name = null);

[UsedImplicitly(ImplicitUseTargetFlags.WithMembers)]
public sealed record ShaderContractBlendState(
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    ShaderStateValue? SrcBlend = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    ShaderStateValue? DestBlend = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    ShaderStateValue? SrcBlendAlpha = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    ShaderStateValue? DestBlendAlpha = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    ShaderStateValue? BlendOp = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    ShaderStateValue? BlendOpAlpha = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    ShaderStateValue? ColorMask = null);

[UsedImplicitly(ImplicitUseTargetFlags.WithMembers)]
public sealed record ShaderContractStencilState(
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    ShaderStateValue? Ref = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    ShaderStateValue? ReadMask = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    ShaderStateValue? WriteMask = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    ShaderStateValue? Comp = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    ShaderStateValue? Pass = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    ShaderStateValue? Fail = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    ShaderStateValue? ZFail = null);

[UsedImplicitly(ImplicitUseTargetFlags.WithMembers)]
public sealed record ShaderContractPassState(
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    ShaderStateValue? Cull = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    ShaderStateValue? ZWrite = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    ShaderStateValue? ZTest = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    ShaderContractBlendState? Blend = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    ShaderStateValue? OffsetFactor = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    ShaderStateValue? OffsetUnits = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    ShaderStateValue? AlphaToMask = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    ShaderContractStencilState? Stencil = null);

[UsedImplicitly(ImplicitUseTargetFlags.WithMembers)]
public sealed record ShaderContractPass(
    int Index,
    string Type,
    string? UseName,
    Dictionary<string, string>? Tags,
    List<ShaderContractVariant>? Variants,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    ShaderContractPassState? State = null);

[UsedImplicitly(ImplicitUseTargetFlags.WithMembers)]
public sealed record ShaderContractDocument(
    string Name,
    List<ShaderContractProperty> Properties,
    List<ShaderContractPass> Passes,
    int? GraphicsTier = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    Dictionary<string, string>? SubShaderTags = null);

[UsedImplicitly(ImplicitUseTargetFlags.WithMembers)]
public sealed class VariantVerificationReport
{
    public int Pass { get; init; }

    public required string Tag { get; init; }

    public required List<string> Keywords { get; init; }

    public bool Passed { get; set; }

    public bool VsCompileOk { get; set; }

    public bool PsCompileOk { get; set; }

    public int VsDxbcBytes { get; set; }

    public int PsDxbcBytes { get; set; }

    public int OrigVsDxbcBytes { get; set; }

    public int OrigPsDxbcBytes { get; set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? GsCompileOk { get; set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? GsDxbcBytes { get; set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? OrigGsDxbcBytes { get; set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? HsCompileOk { get; set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? HsDxbcBytes { get; set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? OrigHsDxbcBytes { get; set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? DsCompileOk { get; set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? DsDxbcBytes { get; set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? OrigDsDxbcBytes { get; set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<string>? LinkageIssues { get; set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<string>? MissingBindings { get; set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? WarpOk { get; set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? WarpTargetCount { get; set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public double? WarpMae { get; set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public double[]? WarpChannelMae { get; set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public double? WarpDepthMae { get; set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public double? WarpMaxAbsErr { get; set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public double? WarpMatchRatio1e3 { get; set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? WarpDiscardMismatches { get; set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? WarpNanMismatches { get; set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? WarpActivePixelsOrig { get; set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? WarpActivePixelsNew { get; set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? WarpWorstSample { get; set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? WarpProbeMode { get; set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public ulong? WarpPsInvocationsOrig { get; set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public ulong? WarpPsInvocationsNew { get; set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<ComputeUavDiffReport>? WarpUavDiffs { get; set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<string>? BindingHints { get; set; }

    public List<string> Errors { get; set; } = [];
}

[UsedImplicitly(ImplicitUseTargetFlags.WithMembers)]
public sealed record ShaderVerificationReport(
    string Shader,
    bool Passed,
    long ElapsedMs,
    List<string> GlobalErrors,
    List<VariantVerificationReport> Variants);

[UsedImplicitly(ImplicitUseTargetFlags.WithMembers)]
public sealed record ComputeContractKernel(
    string Name,
    string Tag,
    List<string> Keywords,
    string CsDxbc,
    ShaderStageParams? CsParams,
    uint[]? Dispatch = null);

[UsedImplicitly(ImplicitUseTargetFlags.WithMembers)]
public sealed record ComputeContractDocument(
    string Name,
    List<ComputeContractKernel> Kernels);

[UsedImplicitly(ImplicitUseTargetFlags.WithMembers)]
public sealed class ComputeUavDiffReport
{
    public required string Name { get; init; }

    public int OrigSlot { get; init; }

    public int NewSlot { get; init; }

    public required string Kind { get; init; }

    public bool Ok { get; set; }

    public int TotalElements { get; set; }

    public int ModifiedOrig { get; set; }

    public int ModifiedNew { get; set; }

    public int BitwiseMismatches { get; set; }

    public int NanMismatches { get; set; }

    public double Mae { get; set; }

    public double MaxAbsErr { get; set; }

    public double MatchRatio1e3 { get; set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public uint? CounterOrig { get; set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public uint? CounterNew { get; set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? WorstSample { get; set; }
}

[UsedImplicitly(ImplicitUseTargetFlags.WithMembers)]
public sealed class ComputeKernelVerificationReport
{
    public required string Kernel { get; init; }

    public required string Tag { get; init; }

    public required List<string> Keywords { get; init; }

    public bool Passed { get; set; }

    public bool CsCompileOk { get; set; }

    public int CsDxbcBytes { get; set; }

    public int OrigCsDxbcBytes { get; set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public uint[]? ThreadGroupSizeOrig { get; set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public uint[]? ThreadGroupSizeNew { get; set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<string>? MissingBindings { get; set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? WarpOk { get; set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<ComputeUavDiffReport>? UavDiffs { get; set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<string>? BindingHints { get; set; }

    public List<string> Errors { get; set; } = [];
}

[UsedImplicitly(ImplicitUseTargetFlags.WithMembers)]
public sealed record ComputeVerificationReport(
    string Shader,
    bool Passed,
    long ElapsedMs,
    List<string> GlobalErrors,
    List<ComputeKernelVerificationReport> Kernels);
