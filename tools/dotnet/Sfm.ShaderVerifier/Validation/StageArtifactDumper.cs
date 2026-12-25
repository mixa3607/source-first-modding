using System.Text.Json;
using Sfm.Common.Models;
using Sfm.Common.Services;
using Sfm.UnityShaderCompiler;

namespace Sfm.ShaderVerifier.Validation;

internal static class StageArtifactDumper
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
    };

    public static void DumpStageArtifacts(
        string dumpDir,
        int passIndex,
        string stage,
        string tag,
        UscCompileResult result)
    {
        if (!result.Ok || result.Dxbc.Length == 0)
            return;

        var prefix = Path.Combine(dumpDir, $"p{passIndex}_{stage}_{tag}");
        DumpBindingsAndDxbc(prefix, result.Dxbc, result.Bindings);
    }

    public static void DumpComputeArtifacts(
        string dumpDir,
        string kernelName,
        string tag,
        byte[] dxbc,
        CompiledStageBindings bindings)
    {
        if (dxbc.Length == 0)
            return;

        var safeKernel = SanitizeFileToken(kernelName);
        var safeTag = SanitizeFileToken(tag);
        var prefix = Path.Combine(dumpDir, $"cs_{safeKernel}_{safeTag}");
        DumpBindingsAndDxbc(prefix, dxbc, bindings);
    }

    private static void DumpBindingsAndDxbc(string prefix, byte[] dxbc, CompiledStageBindings bindings)
    {
        File.WriteAllBytes(prefix + ".dxbc", dxbc);

        var cbBindings = new List<ShaderCbBinding>();
        var constantBuffers = new List<ShaderConstantBuffer>();
        foreach (var cb in bindings.ConstantBuffers.Values)
        {
            if (cb.Slot >= 0)
                cbBindings.Add(new ShaderCbBinding(cb.Name, cb.Slot));

            var fields = new List<ShaderBufferField>();
            var matrices = new List<ShaderBufferField>();
            foreach (var v in cb.Vars)
            {
                var item = new ShaderBufferField(v.Name, v.Offset, v.Rows, v.Cols, v.ArraySize, Type: v.DataType is { } dt ? (int)dt : null);
                if (v.IsMatrix)
                    matrices.Add(item);
                else
                    fields.Add(item);
            }

            constantBuffers.Add(new ShaderConstantBuffer(cb.Name, cb.Size, fields, matrices));
        }

        var textures = bindings.Textures
            .Select(t => new ShaderTextureBinding(t.Name, t.TSlot, t.SSlot))
            .ToList();

        var buffers = bindings.Buffers
            .Select(b => new ShaderSlotBinding(b.Name, b.Slot))
            .ToList();

        var uavs = bindings.Uavs
            .Select(u => new ShaderSlotBinding(u.Name, u.Slot))
            .ToList();

        var payload = new ShaderStageParams(
            cbBindings,
            constantBuffers,
            textures,
            buffers.Count > 0 ? buffers : null,
            uavs.Count > 0 ? uavs : null);
        File.WriteAllText(prefix + ".bindings.json", JsonSerializer.Serialize(payload, JsonOptions), FileOps.Utf8NoBom);
    }

    private static string SanitizeFileToken(string token) =>
        string.Concat(token.Select(c => char.IsLetterOrDigit(c) || c is '_' or '-' ? c : '_'));
}
