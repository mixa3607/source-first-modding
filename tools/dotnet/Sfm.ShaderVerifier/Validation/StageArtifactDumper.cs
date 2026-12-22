using System.Text;
using System.Text.Json;
using Sfm.ShaderVerifier.Models;
using Sfm.UnityShaderCompiler;

namespace Sfm.ShaderVerifier.Validation;

internal static class StageArtifactDumper
{
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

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

        var cbBindings = new List<ContractCbBinding>();
        var constantBuffers = new List<ContractConstantBuffer>();
        foreach (var cb in result.Bindings.ConstantBuffers.Values)
        {
            if (cb.Slot >= 0)
                cbBindings.Add(new ContractCbBinding(cb.Name, cb.Slot));

            var fields = new List<ContractBufferField>();
            var matrices = new List<ContractBufferField>();
            foreach (var v in cb.Vars)
            {
                var item = new ContractBufferField(v.Name, v.Offset, v.Rows, v.Cols, v.ArraySize);
                if (v.IsMatrix)
                    matrices.Add(item);
                else
                    fields.Add(item);
            }

            constantBuffers.Add(new ContractConstantBuffer(cb.Name, cb.Size, fields, matrices));
        }

        var textures = result.Bindings.Textures
            .Select(t => new ContractTextureBinding(t.Name, t.TSlot, t.SSlot))
            .ToList();

        var payload = new ContractStageParams(cbBindings, constantBuffers, textures);
        File.WriteAllText(prefix + ".bindings.json", JsonSerializer.Serialize(payload, JsonOptions), Utf8NoBom);
    }
}
