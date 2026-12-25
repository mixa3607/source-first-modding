using System.Text.Json;
using System.Text.Json.Serialization;
using JetBrains.Annotations;

namespace Sfm.Tools.Services.Unity.Shaders;

[UsedImplicitly(ImplicitUseTargetFlags.WithMembers)]
public sealed record ShaderBufferField(
    string Name,
    int Offset,
    string Reg,
    int CompOffset,
    int Rows,
    int Cols,
    int ArraySize,
    int Type);

[UsedImplicitly(ImplicitUseTargetFlags.WithMembers)]
public sealed record ShaderMatrixField(
    string Name,
    int Offset,
    string Reg,
    int Rows,
    int Cols,
    int ArraySize,
    int Type = 0);

[UsedImplicitly(ImplicitUseTargetFlags.WithMembers)]
public sealed record ShaderConstantBuffer(
    string Name,
    int Size,
    List<ShaderBufferField> Fields,
    List<ShaderMatrixField> Matrices);

[UsedImplicitly(ImplicitUseTargetFlags.WithMembers)]
public sealed record ShaderTextureBinding(
    string Name,
    int TSlot,
    int SSlot,
    int Dim);

[UsedImplicitly(ImplicitUseTargetFlags.WithMembers)]
public sealed record ShaderCbBinding(string Name, int CbSlot);

[UsedImplicitly(ImplicitUseTargetFlags.WithMembers)]
public sealed record ShaderSlotBinding(string Name, int Slot);

[UsedImplicitly(ImplicitUseTargetFlags.WithMembers)]
[JsonObjectCreationHandling(JsonObjectCreationHandling.Populate)]
public sealed class ShaderSubProgramParams
{
    public List<int[]> Channels { get; } = [];
    public List<ShaderConstantBuffer> ConstantBuffers { get; } = [];
    public List<ShaderTextureBinding> Textures { get; } = [];
    public List<ShaderCbBinding> CbBindings { get; } = [];
    public List<ShaderSlotBinding> Buffers { get; } = [];
    public List<ShaderSlotBinding> Uavs { get; } = [];

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ParseNote { get; set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ParseError { get; set; }
}

public sealed record ShaderSubProgramEntry(
    List<string> GlobalKeywords,
    List<string> LocalKeywords,
    byte[] Dxbc,
    ShaderSubProgramParams Params);

[UsedImplicitly(ImplicitUseTargetFlags.WithMembers)]
public sealed record ShaderPropertyMeta(
    string Name,
    string Desc,
    int Type,
    uint Flags,
    List<double> Def,
    JsonElement? DefTex,
    List<string>? Attributes = null);

[UsedImplicitly(ImplicitUseTargetFlags.WithMembers)]
public sealed record ShaderVariantMeta(
    string Stage,
    string Tag,
    int BlobIndex,
    List<string> GlobalKeywords,
    List<string> LocalKeywords,
    List<string> CustomKeywords,
    string DxbcFile,
    string HlslFile,
    int DxbcBytes,
    ShaderSubProgramParams Params);

[UsedImplicitly(ImplicitUseTargetFlags.WithMembers)]
public sealed record ShaderPassMeta(
    int Index,
    string Name,
    int? Type,
    JsonElement? Tags,
    JsonElement? Cull,
    JsonElement? ZWrite,
    JsonElement? ZTest,
    JsonElement? RtBlend0,
    JsonElement? AlphaToMask,
    List<string> Keywords,
    List<string[]> CoOccurringKeywords,
    int VpCount,
    int FpCount,
    List<ShaderVariantMeta> Variants,
    string? UseName = null,
    string? TextureName = null,
    JsonElement? OffsetFactor = null,
    JsonElement? OffsetUnits = null,
    JsonElement? StencilRef = null,
    JsonElement? StencilReadMask = null,
    JsonElement? StencilWriteMask = null,
    JsonElement? StencilOp = null);

[UsedImplicitly(ImplicitUseTargetFlags.WithMembers)]
public sealed record ShaderExtractMeta(
    string Name,
    string Fallback,
    JsonElement? DefaultTextures,
    JsonElement? NonModifiableTextures,
    List<ShaderPropertyMeta> Props,
    List<ShaderPassMeta> Passes,
    string? CustomEditor = null,
    int? SubShaderLod = null,
    JsonElement? SubShaderTags = null,
    string? SourceSha256 = null,
    string? Guid = null,
    string? AssetPath = null);

public sealed record ExtractedDxbcVariant(
    string FileName,
    byte[] Dxbc,
    ShaderSubProgramParams Params);

public sealed record ShaderDumpParseResult(
    ShaderExtractMeta Meta,
    List<ExtractedDxbcVariant> DxbcVariants,
    int VariantsCount,
    int ParseErrors,
    int VsWithConstantBuffers);

internal static class UnityShaderFileNames
{
    public const string DxbcSuffix = ".dxbc";
    public const string DecompiledHlslSuffix = ".3dmigoto.hlsl";
    public const string AnnotatedHlslSuffix = ".annotated.hlsl";

    public static string ReplaceDxbcSuffix(string dxbcPath, string newSuffix) =>
        dxbcPath.EndsWith(DxbcSuffix, StringComparison.OrdinalIgnoreCase)
            ? dxbcPath[..^DxbcSuffix.Length] + newSuffix
            : dxbcPath + newSuffix;
}
