using System.Text.Json.Serialization;
using JetBrains.Annotations;

namespace Sfm.ShaderVerifier.Models;

[UsedImplicitly(ImplicitUseTargetFlags.WithMembers)]
public sealed record ContractProperty(string Name, int Type, double[] Def);

[UsedImplicitly(ImplicitUseTargetFlags.WithMembers)]
public sealed record ContractCbBinding(string Name, int CbSlot);

[UsedImplicitly(ImplicitUseTargetFlags.WithMembers)]
public sealed record ContractBufferField(
    string Name,
    int Offset,
    int Rows,
    int Cols,
    int ArraySize);

[UsedImplicitly(ImplicitUseTargetFlags.WithMembers)]
public sealed record ContractConstantBuffer(
    string Name,
    int Size,
    List<ContractBufferField>? Fields,
    List<ContractBufferField>? Matrices);

[UsedImplicitly(ImplicitUseTargetFlags.WithMembers)]
public sealed record ContractTextureBinding(string Name, int TSlot, int SSlot);

[UsedImplicitly(ImplicitUseTargetFlags.WithMembers)]
public sealed record ContractStageParams(
    List<ContractCbBinding>? CbBindings,
    List<ContractConstantBuffer>? ConstantBuffers,
    List<ContractTextureBinding>? Textures);

[UsedImplicitly(ImplicitUseTargetFlags.WithMembers)]
public sealed record ContractVariant(
    string Tag,
    List<string> Keywords,
    string VsDxbcWin,
    string PsDxbcWin,
    ContractStageParams? VsParams,
    ContractStageParams? PsParams);

[UsedImplicitly(ImplicitUseTargetFlags.WithMembers)]
public sealed record ContractPass(
    int Index,
    string Type,
    string? UseName,
    Dictionary<string, string>? Tags,
    List<ContractVariant>? Variants);

[UsedImplicitly(ImplicitUseTargetFlags.WithMembers)]
public sealed record ShaderContractDocument(
    string Name,
    List<ContractProperty> Properties,
    List<ContractPass> Passes);

public readonly record struct SignatureElement(
    string SemanticName,
    uint SemanticIndex,
    uint Register,
    uint ComponentType,
    byte Mask,
    byte ReadWriteMask);

public sealed class WarpEvalResult
{
    public bool Ok { get; set; }

    public string? Error { get; set; }

    public int TargetCount { get; set; } = 1;

    public int TotalPixels { get; set; }

    public int ActivePixelsOrig { get; set; }

    public int ActivePixelsNew { get; set; }

    public int DiscardMismatches { get; set; }

    public int NanMismatches { get; set; }

    public double Mae { get; set; }

    public double[] ChannelMae { get; } = new double[4];

    public double DepthMae { get; set; }

    public double MaxAbsErr { get; set; }

    public double MatchRatio1e3 { get; set; }

    public string? WorstSample { get; set; }
}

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
    public List<string>? BindingHints { get; set; }

    public List<string> Errors { get; } = [];
}

[UsedImplicitly(ImplicitUseTargetFlags.WithMembers)]
public sealed record ShaderVerificationReport(
    string Shader,
    bool Passed,
    long ElapsedMs,
    List<string> GlobalErrors,
    List<VariantVerificationReport> Variants);
