using System.Text.Json.Serialization;
using JetBrains.Annotations;

namespace Sfm.Common.Models;

[UsedImplicitly(ImplicitUseTargetFlags.WithMembers)]
public sealed record ShaderContractProperty(string Name, int Type, double[] Def);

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
    string? Reg = null);

[UsedImplicitly(ImplicitUseTargetFlags.WithMembers)]
public sealed record ShaderConstantBuffer(
    string Name,
    int Size,
    List<ShaderBufferField>? Fields,
    List<ShaderBufferField>? Matrices);

[UsedImplicitly(ImplicitUseTargetFlags.WithMembers)]
public sealed record ShaderTextureBinding(string Name, int TSlot, int SSlot);

[UsedImplicitly(ImplicitUseTargetFlags.WithMembers)]
public sealed record ShaderStageParams(
    List<ShaderCbBinding>? CbBindings,
    List<ShaderConstantBuffer>? ConstantBuffers,
    List<ShaderTextureBinding>? Textures);

[UsedImplicitly(ImplicitUseTargetFlags.WithMembers)]
public sealed record ShaderContractVariant(
    string Tag,
    List<string> Keywords,
    string VsDxbc,
    string PsDxbc,
    ShaderStageParams? VsParams,
    ShaderStageParams? PsParams);

[UsedImplicitly(ImplicitUseTargetFlags.WithMembers)]
public sealed record ShaderContractPass(
    int Index,
    string Type,
    string? UseName,
    Dictionary<string, string>? Tags,
    List<ShaderContractVariant>? Variants);

[UsedImplicitly(ImplicitUseTargetFlags.WithMembers)]
public sealed record ShaderContractDocument(
    string Name,
    List<ShaderContractProperty> Properties,
    List<ShaderContractPass> Passes);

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
