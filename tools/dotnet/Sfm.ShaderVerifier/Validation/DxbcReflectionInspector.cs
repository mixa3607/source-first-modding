using JetBrains.Annotations;
using Sfm.ShaderVerifier.Models;
using Sfm.UnityShaderCompiler;
using SharpGen.Runtime;
using Vortice.D3DCompiler;
using Vortice.Direct3D;
using Vortice.Direct3D11.Shader;

namespace Sfm.ShaderVerifier.Validation;

public readonly record struct ReflectedBufferField(
    int Offset,
    int Size,
    ShaderVariableType Type);

[UsedImplicitly(ImplicitUseTargetFlags.WithMembers)]
public sealed record ReflectedSrvBinding(
    int Slot,
    string ReflectedName,
    ShaderInputType InputType,
    ShaderResourceViewDimension Dimension,
    ResourceReturnType ReturnType,
    uint NumSamplesOrStride,
    int ComponentCount,
    IReadOnlyList<ReflectedBufferField>? StructFields = null)
{
    public bool IsBuffer =>
        InputType is ShaderInputType.Structured or ShaderInputType.ByteAddress or ShaderInputType.TextureBuffer ||
        (InputType == ShaderInputType.Texture && Dimension == ShaderResourceViewDimension.Buffer);
}

[UsedImplicitly(ImplicitUseTargetFlags.WithMembers)]
public sealed record ReflectedUavBinding(
    int Slot,
    string ReflectedName,
    ShaderInputType InputType,
    ShaderResourceViewDimension Dimension,
    ResourceReturnType ReturnType,
    uint Stride,
    int ComponentCount,
    bool HasCounter,
    bool IsAppendOrConsume,
    IReadOnlyList<ReflectedBufferField>? StructFields = null)
{
    public bool IsBuffer =>
        InputType is ShaderInputType.UnorderedAccessViewRWStructured
            or ShaderInputType.UnorderedAccessViewRWByteAddress
            or ShaderInputType.UnorderedAccessViewAppendStructured
            or ShaderInputType.UnorderedAccessViewConsumeStructured
            or ShaderInputType.UnorderedAccessViewRWStructuredWithCounter ||
        (InputType == ShaderInputType.UnorderedAccessViewRWTyped && Dimension == ShaderResourceViewDimension.Buffer);
}

public sealed record StageReflectionInfo(
    Dictionary<int, ReflectedSrvBinding> Srvs,
    Dictionary<int, ReflectedUavBinding> Uavs,
    Dictionary<int, bool> SamplerIsComparison,
    Dictionary<string, ShaderVariableType> VariableTypes,
    bool HasInterlockedInstructions = false);

public sealed record DxbcStageInfo(
    List<SignatureElement> Inputs,
    List<SignatureElement> Outputs,
    StageReflectionInfo Reflection,
    List<SignatureElement>? PatchConstants = null,
    InputPrimitive InputPrimitive = InputPrimitive.Undefined,
    uint ControlPoints = 0,
    (uint X, uint Y, uint Z) ThreadGroupSize = default,
    bool UsesInstanceId = false)
{
    public List<SignatureElement> PatchConstants { get; init; } = PatchConstants ?? [];

    public static DxbcStageInfo Empty { get; } = new(
        [],
        [],
        new StageReflectionInfo([], [], [], new Dictionary<string, ShaderVariableType>(StringComparer.Ordinal)));
}

public static class DxbcReflectionInspector
{
    private static readonly HashSet<string> SystemInputSemantics = new(StringComparer.OrdinalIgnoreCase)
    {
        "SV_ISFRONTFACE",
        "SV_PRIMITIVEID",
        "SV_SAMPLEINDEX",
        "SV_COVERAGE",
        "SV_GSINSTANCEID",
        "SV_OUTPUTCONTROLPOINTID",
        "SV_DOMAINLOCATION",
        "SV_TESSFACTOR",
        "SV_INSIDETESSFACTOR",
        "SV_DISPATCHTHREADID",
        "SV_GROUPID",
        "SV_GROUPINDEX",
        "SV_GROUPTHREADID",
        "VFACE",
        "VPOS",
    };

    public static DxbcStageInfo InspectStage(byte[] dxbc)
    {
        if (dxbc.Length == 0)
            return DxbcStageInfo.Empty;

        using var reflection = Compiler.Reflect<ID3D11ShaderReflection>(dxbc);
        var desc = reflection.Description;

        var inputs = new List<SignatureElement>((int)desc.InputParameters);
        for (uint i = 0; i < desc.InputParameters; i++)
            inputs.Add(ToElement(reflection.GetInputParameterDescription(i)));

        var outputs = new List<SignatureElement>((int)desc.OutputParameters);
        for (uint i = 0; i < desc.OutputParameters; i++)
            outputs.Add(ToElement(reflection.GetOutputParameterDescription(i)));

        var patchConstants = new List<SignatureElement>((int)desc.PatchConstantParameters);
        for (uint i = 0; i < desc.PatchConstantParameters; i++)
            patchConstants.Add(ToElement(reflection.GetPatchConstantParameterDescription(i)));

        _ = reflection.GetThreadGroupSize(out var tx, out var ty, out var tz);

        var varTypes = new Dictionary<string, ShaderVariableType>(StringComparer.Ordinal);
        var structLayouts = new Dictionary<string, (uint Stride, List<ReflectedBufferField> Fields)>(StringComparer.Ordinal);

        for (uint i = 0; i < desc.ConstantBuffers; i++)
        {
            var cb = reflection.GetConstantBufferByIndex(i);
            ConstantBufferDescription cbDesc;
            try
            {
                cbDesc = cb.Description;
            }
            catch (SharpGenException)
            {
                continue;
            }

            if (cbDesc.Type == ConstantBufferType.ResourceBindInfo)
            {
                if (!string.IsNullOrEmpty(cbDesc.Name) && TryExtractResourceBindStruct(cb, cbDesc, out var stride, out var fields))
                    structLayouts[cbDesc.Name] = (stride, fields);
                continue;
            }

            if (cbDesc.Type != ConstantBufferType.ConstantBuffer)
                continue;

            for (uint vIdx = 0; vIdx < cbDesc.VariableCount; vIdx++)
            {
                var variable = cb.GetVariableByIndex(vIdx);
                var name = variable.Description.Name;
                if (!string.IsNullOrEmpty(name))
                    varTypes[name] = variable.VariableType.Description.Type;
            }
        }

        var srvs = new Dictionary<int, ReflectedSrvBinding>();
        var uavs = new Dictionary<int, ReflectedUavBinding>();
        var samplers = new Dictionary<int, bool>();

        for (uint i = 0; i < desc.BoundResources; i++)
        {
            var binding = reflection.GetResourceBindingDescription(i);
            var count = Math.Max(1u, binding.BindCount);
            var name = binding.Name ?? string.Empty;
            var compCount = DecodeComponentCount(binding.Flags);

            switch (binding.Type)
            {
                case ShaderInputType.Texture:
                case ShaderInputType.TextureBuffer:
                {
                    var dim = binding.Type == ShaderInputType.TextureBuffer
                        ? ShaderResourceViewDimension.Buffer
                        : binding.Dimension;
                    var numSamples = binding.NumSamples;
                    for (uint k = 0; k < count; k++)
                    {
                        var slot = (int)(binding.BindPoint + k);
                        srvs[slot] = new ReflectedSrvBinding(
                            slot,
                            name,
                            binding.Type,
                            dim,
                            binding.ReturnType,
                            numSamples,
                            compCount);
                    }

                    break;
                }

                case ShaderInputType.Structured:
                {
                    var (stride, fields) = ResolveStructuredInfo(binding, structLayouts);
                    for (uint k = 0; k < count; k++)
                    {
                        var slot = (int)(binding.BindPoint + k);
                        srvs[slot] = new ReflectedSrvBinding(
                            slot,
                            name,
                            binding.Type,
                            ShaderResourceViewDimension.Buffer,
                            binding.ReturnType,
                            stride,
                            compCount,
                            fields);
                    }

                    break;
                }

                case ShaderInputType.ByteAddress:
                {
                    for (uint k = 0; k < count; k++)
                    {
                        var slot = (int)(binding.BindPoint + k);
                        srvs[slot] = new ReflectedSrvBinding(
                            slot,
                            name,
                            binding.Type,
                            ShaderResourceViewDimension.BufferExtended,
                            binding.ReturnType,
                            NumSamplesOrStride: 4u,
                            ComponentCount: 1);
                    }

                    break;
                }

                case ShaderInputType.Sampler:
                {
                    var isComparison = (binding.Flags & ShaderInputFlags.ComparisonSampler) != 0;
                    for (uint k = 0; k < count; k++)
                        samplers[(int)(binding.BindPoint + k)] = isComparison;
                    break;
                }

                case ShaderInputType.UnorderedAccessViewRWTyped:
                {
                    var uavStride = (uint)(Math.Clamp(compCount, 1, 4) * 4);
                    for (uint k = 0; k < count; k++)
                    {
                        var slot = (int)(binding.BindPoint + k);
                        uavs[slot] = new ReflectedUavBinding(
                            slot,
                            name,
                            binding.Type,
                            binding.Dimension,
                            binding.ReturnType,
                            uavStride,
                            compCount,
                            HasCounter: false,
                            IsAppendOrConsume: false);
                    }

                    break;
                }

                case ShaderInputType.UnorderedAccessViewRWByteAddress:
                {
                    for (uint k = 0; k < count; k++)
                    {
                        var slot = (int)(binding.BindPoint + k);
                        uavs[slot] = new ReflectedUavBinding(
                            slot,
                            name,
                            binding.Type,
                            ShaderResourceViewDimension.BufferExtended,
                            binding.ReturnType,
                            Stride: 4u,
                            ComponentCount: 1,
                            HasCounter: false,
                            IsAppendOrConsume: false);
                    }

                    break;
                }

                case ShaderInputType.UnorderedAccessViewRWStructured:
                case ShaderInputType.UnorderedAccessViewAppendStructured:
                case ShaderInputType.UnorderedAccessViewConsumeStructured:
                case ShaderInputType.UnorderedAccessViewRWStructuredWithCounter:
                {
                    var (stride, fields) = ResolveStructuredInfo(binding, structLayouts);
                    var isAppendOrConsume = binding.Type is ShaderInputType.UnorderedAccessViewAppendStructured
                        or ShaderInputType.UnorderedAccessViewConsumeStructured;
                    var hasCounter = isAppendOrConsume ||
                        binding.Type == ShaderInputType.UnorderedAccessViewRWStructuredWithCounter;
                    for (uint k = 0; k < count; k++)
                    {
                        var slot = (int)(binding.BindPoint + k);
                        uavs[slot] = new ReflectedUavBinding(
                            slot,
                            name,
                            binding.Type,
                            ShaderResourceViewDimension.Buffer,
                            binding.ReturnType,
                            stride,
                            compCount,
                            hasCounter,
                            isAppendOrConsume,
                            fields);
                    }

                    break;
                }
            }
        }

        var hasInterlocked = desc.InterlockedInstructions > 0;
        var inputPrimitive = desc.InputPrimitive;
        var controlPoints = desc.ControlPoints;
        if (desc.BoundResources == 0)
        {
            DxbcBytecodeDecoder.PopulateFromStrippedBytecode(
                dxbc,
                srvs,
                uavs,
                samplers,
                ref hasInterlocked,
                ref tx,
                ref ty,
                ref tz,
                ref inputPrimitive,
                ref controlPoints);
        }

        var usesInstanceId = inputs.Any(e =>
            e.SemanticName.Equals("SV_InstanceID", StringComparison.OrdinalIgnoreCase));

        return new DxbcStageInfo(
            inputs,
            outputs,
            new StageReflectionInfo(srvs, uavs, samplers, varTypes, hasInterlocked),
            patchConstants,
            inputPrimitive,
            controlPoints,
            (tx, ty, tz),
            usesInstanceId);
    }

    public static CompiledStageBindings ExtractBindingsFromDxbc(byte[] dxbc)
    {
        var bindings = new CompiledStageBindings();
        if (dxbc.Length == 0)
            return bindings;

        using var reflection = Compiler.Reflect<ID3D11ShaderReflection>(dxbc);
        var desc = reflection.Description;

        var cbSlots = new Dictionary<string, int>(StringComparer.Ordinal);
        var samplerSlots = new Dictionary<string, int>(StringComparer.Ordinal);

        for (uint i = 0; i < desc.BoundResources; i++)
        {
            var b = reflection.GetResourceBindingDescription(i);
            var name = b.Name ?? string.Empty;
            var slot = (int)b.BindPoint;
            if (b.Type == ShaderInputType.ConstantBuffer && !string.IsNullOrEmpty(name))
                cbSlots[name] = slot;
            else if (b.Type == ShaderInputType.Sampler && !string.IsNullOrEmpty(name))
                samplerSlots[name] = slot;
        }

        for (uint i = 0; i < desc.BoundResources; i++)
        {
            var b = reflection.GetResourceBindingDescription(i);
            var name = !string.IsNullOrEmpty(b.Name) ? b.Name : $"r{b.BindPoint}";
            var slot = (int)b.BindPoint;

            switch (b.Type)
            {
                case ShaderInputType.Texture when b.Dimension != ShaderResourceViewDimension.Buffer:
                {
                    var sSlot = samplerSlots.TryGetValue("sampler" + name, out var matched)
                        ? matched
                        : samplerSlots.TryGetValue("sampler_" + name.TrimStart('_'), out var matched2)
                            ? matched2
                            : -1;
                    bindings.Textures.Add(new ShaderTexSlot(name, slot, sSlot));
                    break;
                }

                case ShaderInputType.Texture when b.Dimension == ShaderResourceViewDimension.Buffer:
                case ShaderInputType.TextureBuffer:
                case ShaderInputType.Structured:
                case ShaderInputType.ByteAddress:
                    bindings.Buffers.Add(new ShaderBufferSlot(name, slot));
                    break;

                case ShaderInputType.UnorderedAccessViewRWTyped:
                case ShaderInputType.UnorderedAccessViewRWStructured:
                case ShaderInputType.UnorderedAccessViewRWByteAddress:
                case ShaderInputType.UnorderedAccessViewAppendStructured:
                case ShaderInputType.UnorderedAccessViewConsumeStructured:
                case ShaderInputType.UnorderedAccessViewRWStructuredWithCounter:
                    bindings.Uavs.Add(new ShaderUavSlot(name, slot));
                    break;
            }
        }

        for (uint i = 0; i < desc.ConstantBuffers; i++)
        {
            var cb = reflection.GetConstantBufferByIndex(i);
            ConstantBufferDescription cbDesc;
            try
            {
                cbDesc = cb.Description;
            }
            catch (SharpGenException)
            {
                continue;
            }

            if (cbDesc.Type != ConstantBufferType.ConstantBuffer || string.IsNullOrEmpty(cbDesc.Name))
                continue;

            var layout = new ShaderCbLayout
            {
                Name = cbDesc.Name,
                Size = (int)cbDesc.Size,
                Slot = cbSlots.TryGetValue(cbDesc.Name, out var s) ? s : -1,
            };

            for (uint vIdx = 0; vIdx < cbDesc.VariableCount; vIdx++)
            {
                var variable = cb.GetVariableByIndex(vIdx);
                var vDesc = variable.Description;
                if (string.IsNullOrEmpty(vDesc.Name))
                    continue;

                var tDesc = variable.VariableType.Description;
                var isMatrix = tDesc.Class is ShaderVariableClass.MatrixRows or ShaderVariableClass.MatrixColumns;
                var rows = Math.Max(1, (int)tDesc.RowCount);
                var cols = Math.Max(1, (int)tDesc.ColumnCount);
                var arraySize = (int)tDesc.ElementCount;
                layout.Vars.Add(new ShaderVarBinding(
                    vDesc.Name,
                    (int)vDesc.StartOffset,
                    isMatrix,
                    rows,
                    cols,
                    arraySize));
            }

            bindings.ConstantBuffers[cbDesc.Name] = layout;
        }

        return bindings;
    }

    public static int CountPixelTargets(IReadOnlyList<SignatureElement> outputs)
    {
        var maxTarget = -1;
        foreach (var output in outputs)
        {
            if (output.SemanticName.Equals("SV_Target", StringComparison.OrdinalIgnoreCase) &&
                (int)output.SemanticIndex > maxTarget)
            {
                maxTarget = (int)output.SemanticIndex;
            }
        }

        return Math.Clamp(maxTarget + 1, 0, 4);
    }

    public static List<string> CheckVsPsLinkage(
        IReadOnlyList<SignatureElement> vsOutputs,
        IReadOnlyList<SignatureElement> psInputs) =>
        CheckStageLinkage("VS", vsOutputs, "PS", psInputs);

    public static List<string> CheckStageLinkage(
        string producerName,
        IReadOnlyList<SignatureElement> producerOutputs,
        string consumerName,
        IReadOnlyList<SignatureElement> consumerInputs)
    {
        var issues = new List<string>();
        foreach (var cin in consumerInputs)
        {
            if (SystemInputSemantics.Contains(cin.SemanticName))
                continue;

            // In D3D11 consumer input signatures, ReadWriteMask is the mask of components actually read (0 = unused).
            var neededMask = cin.ReadWriteMask;
            if (neededMask == 0)
                continue;

            byte providedMask = 0;
            uint? wrongRegister = null;
            foreach (var pout in producerOutputs)
            {
                if (!string.Equals(pout.SemanticName, cin.SemanticName, StringComparison.OrdinalIgnoreCase) ||
                    pout.SemanticIndex != cin.SemanticIndex)
                {
                    continue;
                }

                // In D3D11 producer output signatures, ReadWriteMask marks components NEVER written.
                var writtenMask = (byte)(pout.Mask & ~pout.ReadWriteMask);
                if (pout.Register == cin.Register)
                    providedMask |= writtenMask;
                else if ((neededMask & writtenMask) != 0)
                    wrongRegister = pout.Register;
            }

            if ((neededMask & ~providedMask) != 0)
            {
                var detail = wrongRegister is not null
                    ? $" ({producerName} writes it to o{wrongRegister} instead of v{cin.Register})"
                    : string.Empty;
                issues.Add(
                    $"{consumerName} reads {cin.SemanticName}{cin.SemanticIndex} at v{cin.Register} (mask=0x{neededMask:X}) " +
                    $"but {producerName} only provides mask=0x{providedMask:X}{detail}");
            }
        }

        return issues;
    }

    private static int DecodeComponentCount(ShaderInputFlags flags) =>
        (((int)(flags & ShaderInputFlags.TextureComponents)) >> 2) + 1;

    private static (uint Stride, IReadOnlyList<ReflectedBufferField>? Fields) ResolveStructuredInfo(
        InputBindingDescription binding,
        Dictionary<string, (uint Stride, List<ReflectedBufferField> Fields)> structLayouts)
    {
        var stride = binding.NumSamples;
        IReadOnlyList<ReflectedBufferField>? fields = null;
        if (!string.IsNullOrEmpty(binding.Name) && structLayouts.TryGetValue(binding.Name, out var info))
        {
            if (stride == 0)
                stride = info.Stride;
            if (info.Fields.Count > 0)
                fields = info.Fields;
        }

        return (Math.Max(4u, stride), fields);
    }

    private static bool TryExtractResourceBindStruct(
        ID3D11ShaderReflectionConstantBuffer cb,
        ConstantBufferDescription cbDesc,
        out uint stride,
        out List<ReflectedBufferField> fields)
    {
        stride = cbDesc.Size;
        fields = [];
        if (cbDesc.VariableCount == 0)
            return false;

        try
        {
            var elemVar = cb.GetVariableByIndex(0);
            var vDesc = elemVar.Description;
            if (vDesc.Size > 0)
                stride = vDesc.Size;

            CollectTypeFields(elemVar.VariableType, baseOffset: 0, (int)stride, fields);
            return stride > 0;
        }
        catch (SharpGenException)
        {
            return false;
        }
    }

    private static void CollectTypeFields(
        ID3D11ShaderReflectionType type,
        int baseOffset,
        int enclosingSize,
        List<ReflectedBufferField> fields)
    {
        var desc = type.Description;
        var elemCount = Math.Max(1, (int)desc.ElementCount);

        if (desc.Class == ShaderVariableClass.Struct && desc.MemberCount > 0)
        {
            var structStride = ComputeStructStride(type, desc, enclosingSize, elemCount);
            for (var e = 0; e < elemCount; e++)
            {
                var elemBase = baseOffset + (e * structStride);
                for (uint m = 0; m < desc.MemberCount; m++)
                {
                    var memberType = type.GetMemberTypeByIndex(m);
                    var memberDesc = memberType.Description;
                    var nextOffset = m + 1 < desc.MemberCount
                        ? (int)type.GetMemberTypeByIndex(m + 1).Description.Offset
                        : structStride;
                    var memberBudget = Math.Max(4, nextOffset - (int)memberDesc.Offset);
                    CollectTypeFields(memberType, elemBase + (int)memberDesc.Offset, memberBudget, fields);
                }
            }

            return;
        }

        var scalarBytes = desc.Type == ShaderVariableType.Double ? 8 : 4;
        var rows = Math.Max(1, (int)desc.RowCount);
        var cols = Math.Max(1, (int)desc.ColumnCount);
        var totalSize = rows * cols * elemCount * scalarBytes;
        if (totalSize > 0)
            fields.Add(new ReflectedBufferField(baseOffset, totalSize, desc.Type));
    }

    private static int ComputeStructStride(
        ID3D11ShaderReflectionType type,
        ShaderTypeDescription desc,
        int enclosingSize,
        int elemCount)
    {
        if (enclosingSize > 0 && enclosingSize % elemCount == 0)
            return enclosingSize / elemCount;

        var last = type.GetMemberTypeByIndex(desc.MemberCount - 1).Description;
        var lastScalars = Math.Max(1, (int)last.RowCount) * Math.Max(1, (int)last.ColumnCount) * Math.Max(1, (int)last.ElementCount);
        return (int)last.Offset + (lastScalars * 4);
    }

    private static SignatureElement ToElement(ShaderParameterDescription p) =>
        new(
            SemanticName: p.SemanticName ?? string.Empty,
            SemanticIndex: p.SemanticIndex,
            Register: p.Register,
            ComponentType: (uint)p.ComponentType,
            Mask: (byte)p.UsageMask,
            ReadWriteMask: (byte)p.ReadWriteMask);
}
