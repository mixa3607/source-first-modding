using System.Text.Json.Serialization;
using JetBrains.Annotations;
using Sfm.Common.Models;

namespace Sfm.Tools.Services.Unity.Shaders;

[UsedImplicitly(ImplicitUseTargetFlags.WithMembers)]
public sealed record ComputeBuiltinSampler(
    int Sampler,
    int BindPoint,
    string Name);

[UsedImplicitly(ImplicitUseTargetFlags.WithMembers)]
public sealed record ComputeResourceBinding(
    string Name,
    int BindPoint,
    int SamplerBindPoint,
    int TexDimension);

[UsedImplicitly(ImplicitUseTargetFlags.WithMembers)]
[JsonObjectCreationHandling(JsonObjectCreationHandling.Populate)]
public sealed class ComputeKernelParams
{
    public List<ShaderCbBinding> CbBindings { get; } = [];
    public List<ShaderConstantBuffer> ConstantBuffers { get; } = [];
    public List<ComputeResourceBinding> Textures { get; } = [];
    public List<ComputeBuiltinSampler> BuiltinSamplers { get; } = [];
    public List<ComputeResourceBinding> InBuffers { get; } = [];
    public List<ComputeResourceBinding> OutBuffers { get; } = [];

    public ShaderStageParams ToStageParams() =>
        new(
            CbBindings: CbBindings
                .Select(b => new Sfm.Common.Models.ShaderCbBinding(b.Name, b.CbSlot))
                .ToList(),
            ConstantBuffers: ConstantBuffers
                .Select(cb => new Sfm.Common.Models.ShaderConstantBuffer(
                    cb.Name,
                    cb.Size,
                    cb.Fields.Select(f => new Sfm.Common.Models.ShaderBufferField(
                        f.Name, f.Offset, f.Rows, f.Cols, f.ArraySize, f.Reg, f.Type)).ToList(),
                    cb.Matrices.Select(m => new Sfm.Common.Models.ShaderBufferField(
                        m.Name, m.Offset, m.Rows, m.Cols, m.ArraySize, m.Reg, m.Type)).ToList()))
                .ToList(),
            Textures: Textures
                .Select(t => new Sfm.Common.Models.ShaderTextureBinding(t.Name, t.BindPoint, t.SamplerBindPoint))
                .ToList(),
            Buffers: InBuffers
                .Select(b => new Sfm.Common.Models.ShaderSlotBinding(b.Name, b.BindPoint))
                .ToList(),
            Uavs: OutBuffers
                .Select(u => new Sfm.Common.Models.ShaderSlotBinding(u.Name, u.BindPoint))
                .ToList());
}

[UsedImplicitly(ImplicitUseTargetFlags.WithMembers)]
public sealed record ComputeVariantMeta(
    string Tag,
    List<string> Keywords,
    uint[] ThreadGroupSize,
    ulong Requirements,
    string DxbcFile,
    string HlslFile,
    int DxbcBytes,
    ComputeKernelParams Params);

[UsedImplicitly(ImplicitUseTargetFlags.WithMembers)]
public sealed record ComputeKernelMeta(
    int Index,
    string Name,
    List<string> GlobalKeywords,
    List<string> LocalKeywords,
    List<string> DynamicKeywords,
    List<ComputeVariantMeta> Variants);

[UsedImplicitly(ImplicitUseTargetFlags.WithMembers)]
public sealed record ComputeExtractMeta(
    string Name,
    string Slug,
    string? Guid,
    string? AssetPath,
    string SourceSha256,
    List<ComputeKernelMeta> Kernels);

public sealed record ExtractedComputeDxbcVariant(
    string FileName,
    byte[] Dxbc,
    ComputeKernelParams Params,
    uint[] ThreadGroupSize);

public sealed record ComputeAssetParseResult(
    string Name,
    List<ComputeKernelMeta> Kernels,
    List<ExtractedComputeDxbcVariant> DxbcVariants,
    string SourceSha256,
    int VariantCount);

public sealed record ComputeAssetSummary(
    string Name,
    List<string> KernelNames,
    int VariantCount);
