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
        File.WriteAllBytes(prefix + ".dxbc", result.Dxbc);

        var cbBindings = new List<ShaderCbBinding>();
        var constantBuffers = new List<ShaderConstantBuffer>();
        foreach (var cb in result.Bindings.ConstantBuffers.Values)
        {
            if (cb.Slot >= 0)
                cbBindings.Add(new ShaderCbBinding(cb.Name, cb.Slot));

            var fields = new List<ShaderBufferField>();
            var matrices = new List<ShaderBufferField>();
            foreach (var v in cb.Vars)
            {
                var item = new ShaderBufferField(v.Name, v.Offset, v.Rows, v.Cols, v.ArraySize);
                if (v.IsMatrix)
                    matrices.Add(item);
                else
                    fields.Add(item);
            }

            constantBuffers.Add(new ShaderConstantBuffer(cb.Name, cb.Size, fields, matrices));
        }

        var textures = result.Bindings.Textures
            .Select(t => new ShaderTextureBinding(t.Name, t.TSlot, t.SSlot))
            .ToList();

        var payload = new ShaderStageParams(cbBindings, constantBuffers, textures);
        File.WriteAllText(prefix + ".bindings.json", JsonSerializer.Serialize(payload, JsonOptions), FileOps.Utf8NoBom);
    }
}
