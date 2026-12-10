using System.Text.Json;
using System.Text.Json.Serialization;

namespace Sfm.Tools.Commands.Unity;

internal sealed record ShaderBufferField(
    string Name,
    int Offset,
    string Reg,
    int CompOffset,
    int Rows,
    int Cols,
    int ArraySize,
    int Type);

internal sealed record ShaderMatrixField(
    string Name,
    int Offset,
    string Reg,
    int Rows,
    int Cols,
    int ArraySize);

internal sealed record ShaderConstantBuffer(
    string Name,
    int Size,
    List<ShaderBufferField> Fields,
    List<ShaderMatrixField> Matrices);

internal sealed record ShaderTextureBinding(
    string Name,
    int TSlot,
    int SSlot,
    int Dim);

internal sealed record ShaderCbBinding(string Name, int CbSlot);

internal sealed record ShaderSlotBinding(string Name, int Slot);

internal sealed class ShaderSubProgramParams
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

internal sealed record ShaderSubProgramEntry(
    uint Version,
    uint ProgramType,
    List<string> GlobalKeywords,
    List<string> LocalKeywords,
    byte[] Dxbc,
    ShaderSubProgramParams Params);

internal sealed record ShaderPropertyMeta(
    string Name,
    string Desc,
    int Type,
    uint Flags,
    List<double> Def,
    JsonElement? DefTex);

internal sealed record ShaderVariantMeta(
    string Stage,
    string Tag,
    int BlobIndex,
    List<string> GlobalKeywords,
    List<string> LocalKeywords,
    string DxbcFile,
    string HlslFile,
    int DxbcBytes,
    ShaderSubProgramParams Params);

internal sealed record ShaderPassMeta(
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
    List<ShaderVariantMeta> Variants);

internal sealed record ShaderExtractMeta(
    string Name,
    string Fallback,
    JsonElement? DefaultTextures,
    JsonElement? NonModifiableTextures,
    List<ShaderPropertyMeta> Props,
    List<ShaderPassMeta> Passes);

internal sealed record UnityShaderExtractOptions(
    string UnityDbPath,
    string PrimaryRoot,
    string OutDir,
    IReadOnlyList<string> NamePrefixes,
    string? DecompilerPath);

internal sealed record UnityShaderExtractSummary(
    string Name,
    string Slug,
    int PropsCount,
    int PassesCount,
    int VariantsCount,
    List<string> Pass0PsVariants);

internal sealed record UnityShaderExtractResult(
    string OutDir,
    int ShadersExtracted,
    int DxbcExtracted,
    int ParseErrors,
    int VsWithConstantBuffers,
    int DecompiledOk,
    int DecompiledFailed,
    int AnnotatedCount,
    string? DecompilerUsed,
    List<UnityShaderExtractSummary> Shaders);
