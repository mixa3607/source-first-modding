using Sfm.ShaderVerifier.Models;
using Vortice.D3DCompiler;
using Vortice.Direct3D;
using Vortice.Direct3D11.Shader;

namespace Sfm.ShaderVerifier.Validation;

public sealed record StageReflectionInfo(
    Dictionary<int, ShaderResourceViewDimension> ResourceDimensions,
    Dictionary<int, bool> SamplerIsComparison,
    Dictionary<string, ShaderVariableType> VariableTypes);

public static class DxbcReflectionInspector
{
    public static (List<SignatureElement> Inputs, List<SignatureElement> Outputs) ReadSignatures(byte[] dxbc)
    {
        if (dxbc.Length == 0)
            return ([], []);

        using var reflection = Compiler.Reflect<ID3D11ShaderReflection>(dxbc);
        var desc = reflection.Description;
        var inputs = new List<SignatureElement>((int)desc.InputParameters);
        for (uint i = 0; i < desc.InputParameters; i++)
            inputs.Add(ToElement(reflection.GetInputParameterDescription(i)));

        var outputs = new List<SignatureElement>((int)desc.OutputParameters);
        for (uint i = 0; i < desc.OutputParameters; i++)
            outputs.Add(ToElement(reflection.GetOutputParameterDescription(i)));

        return (inputs, outputs);
    }

    public static int CountPixelTargets(byte[] psDxbc)
    {
        var (_, outputs) = ReadSignatures(psDxbc);
        return CountPixelTargets(outputs);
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

    public static StageReflectionInfo ReadStageReflection(byte[] dxbc)
    {
        var dims = new Dictionary<int, ShaderResourceViewDimension>();
        var samplers = new Dictionary<int, bool>();
        var varTypes = new Dictionary<string, ShaderVariableType>(StringComparer.Ordinal);
        if (dxbc.Length == 0)
            return new StageReflectionInfo(dims, samplers, varTypes);

        using var reflection = Compiler.Reflect<ID3D11ShaderReflection>(dxbc);
        var desc = reflection.Description;
        for (uint i = 0; i < desc.BoundResources; i++)
        {
            var binding = reflection.GetResourceBindingDescription(i);
            var count = Math.Max(1u, binding.BindCount);
            if (binding.Type == ShaderInputType.Texture)
            {
                for (uint k = 0; k < count; k++)
                    dims[(int)(binding.BindPoint + k)] = binding.Dimension;
            }
            else if (binding.Type == ShaderInputType.Sampler)
            {
                var isComparison = (binding.Flags & ShaderInputFlags.ComparisonSampler) != 0;
                for (uint k = 0; k < count; k++)
                    samplers[(int)(binding.BindPoint + k)] = isComparison;
            }
        }

        for (uint i = 0; i < desc.ConstantBuffers; i++)
        {
            var cb = reflection.GetConstantBufferByIndex(i);
            var cbDesc = cb.Description;
            for (uint vIdx = 0; vIdx < cbDesc.VariableCount; vIdx++)
            {
                var variable = cb.GetVariableByIndex(vIdx);
                var name = variable.Description.Name;
                if (!string.IsNullOrEmpty(name))
                    varTypes[name] = variable.VariableType.Description.Type;
            }
        }

        return new StageReflectionInfo(dims, samplers, varTypes);
    }

    public static List<string> CheckVsPsLinkage(byte[] vsDxbc, byte[] psDxbc)
    {
        var (_, vsOutputs) = ReadSignatures(vsDxbc);
        var (psInputs, _) = ReadSignatures(psDxbc);
        return CheckVsPsLinkage(vsOutputs, psInputs);
    }

    public static List<string> CheckVsPsLinkage(
        IReadOnlyList<SignatureElement> vsOutputs,
        IReadOnlyList<SignatureElement> psInputs)
    {
        var issues = new List<string>();
        foreach (var pin in psInputs)
        {
            var upper = pin.SemanticName.ToUpperInvariant();
            if (upper is "SV_ISFRONTFACE" or "SV_PRIMITIVEID" or "SV_SAMPLEINDEX" or "SV_COVERAGE" or "VFACE" or "VPOS")
                continue;

            // In D3D11 PS input signatures, ReadWriteMask is the mask of components actually read by the PS (0 = unused).
            var neededMask = pin.ReadWriteMask;
            if (neededMask == 0)
                continue;

            byte providedMask = 0;
            uint? wrongRegister = null;
            foreach (var vout in vsOutputs)
            {
                if (!string.Equals(vout.SemanticName, pin.SemanticName, StringComparison.OrdinalIgnoreCase) ||
                    vout.SemanticIndex != pin.SemanticIndex)
                {
                    continue;
                }

                // In D3D11 VS output signatures, ReadWriteMask marks components NEVER written by the VS.
                var writtenMask = (byte)(vout.Mask & ~vout.ReadWriteMask);
                if (vout.Register == pin.Register)
                    providedMask |= writtenMask;
                else if ((neededMask & writtenMask) != 0)
                    wrongRegister = vout.Register;
            }

            if ((neededMask & ~providedMask) != 0)
            {
                var detail = wrongRegister is not null
                    ? $" (VS writes it to o{wrongRegister} instead of v{pin.Register})"
                    : string.Empty;
                issues.Add(
                    $"PS reads {pin.SemanticName}{pin.SemanticIndex} at v{pin.Register} (mask=0x{neededMask:X}) " +
                    $"but VS only provides mask=0x{providedMask:X}{detail}");
            }
        }

        return issues;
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
