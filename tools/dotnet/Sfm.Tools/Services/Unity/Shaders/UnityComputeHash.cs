using System.Buffers;
using System.Security.Cryptography;
using System.Text.Json;

namespace Sfm.Tools.Services.Unity.Shaders;

internal static class UnityComputeHash
{
    public static string ComputeSourceSha256(
        string name,
        IReadOnlyList<(ComputeKernelMeta Kernel, IReadOnlyList<byte[]> VariantBlobs)> kernels)
    {
        var buffer = new ArrayBufferWriter<byte>(4096);
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            writer.WriteString("name", name);
            writer.WriteStartArray("kernels");
            for (var ki = 0; ki < kernels.Count; ki++)
            {
                var (kernel, blobs) = kernels[ki];
                writer.WriteStartObject();
                writer.WriteString("name", kernel.Name);
                writer.WriteStartArray("variants");
                for (var vi = 0; vi < kernel.Variants.Count; vi++)
                {
                    var v = kernel.Variants[vi];
                    var dxbc = vi < blobs.Count ? blobs[vi] : [];
                    writer.WriteStartObject();
                    writer.WriteStartArray("keywords");
                    foreach (var kw in v.Keywords)
                        writer.WriteStringValue(kw);
                    writer.WriteEndArray();

                    writer.WriteStartArray("threadGroupSize");
                    foreach (var dim in v.ThreadGroupSize)
                        writer.WriteNumberValue(dim);
                    writer.WriteEndArray();

                    WriteBindings(writer, "cbs", v.Params.CbBindings.Select(b => (b.Name, b.CbSlot, -1, -1)));
                    WriteBindings(writer, "textures", v.Params.Textures.Select(t => (t.Name, t.BindPoint, t.SamplerBindPoint, t.TexDimension)));
                    WriteBindings(writer, "inBuffers", v.Params.InBuffers.Select(b => (b.Name, b.BindPoint, b.SamplerBindPoint, b.TexDimension)));
                    WriteBindings(writer, "outBuffers", v.Params.OutBuffers.Select(u => (u.Name, u.BindPoint, u.SamplerBindPoint, u.TexDimension)));

                    writer.WriteStartArray("builtinSamplers");
                    foreach (var s in v.Params.BuiltinSamplers)
                    {
                        writer.WriteStartObject();
                        writer.WriteNumber("sampler", s.Sampler);
                        writer.WriteNumber("bindPoint", s.BindPoint);
                        writer.WriteEndObject();
                    }

                    writer.WriteEndArray();

                    writer.WriteStartArray("constantBuffers");
                    foreach (var cb in v.Params.ConstantBuffers)
                    {
                        writer.WriteStartObject();
                        writer.WriteString("name", cb.Name);
                        writer.WriteNumber("size", cb.Size);
                        writer.WriteStartArray("fields");
                        foreach (var f in cb.Fields)
                        {
                            writer.WriteStartObject();
                            writer.WriteString("name", f.Name);
                            writer.WriteNumber("offset", f.Offset);
                            writer.WriteNumber("rows", f.Rows);
                            writer.WriteNumber("cols", f.Cols);
                            writer.WriteNumber("arraySize", f.ArraySize);
                            writer.WriteNumber("type", f.Type);
                            writer.WriteEndObject();
                        }

                        writer.WriteEndArray();
                        if (cb.Matrices.Count > 0)
                        {
                            writer.WriteStartArray("matrices");
                            foreach (var m in cb.Matrices)
                            {
                                writer.WriteStartObject();
                                writer.WriteString("name", m.Name);
                                writer.WriteNumber("offset", m.Offset);
                                writer.WriteNumber("rows", m.Rows);
                                writer.WriteNumber("cols", m.Cols);
                                writer.WriteNumber("arraySize", m.ArraySize);
                                writer.WriteNumber("type", m.Type);
                                writer.WriteEndObject();
                            }

                            writer.WriteEndArray();
                        }

                        writer.WriteEndObject();
                    }

                    writer.WriteEndArray();

                    writer.WriteString("code", Convert.ToHexStringLower(dxbc));
                    writer.WriteEndObject();
                }

                writer.WriteEndArray();
                writer.WriteEndObject();
            }

            writer.WriteEndArray();
            writer.WriteEndObject();
        }

        return Convert.ToHexStringLower(SHA256.HashData(buffer.WrittenSpan));
    }

    public static string ComputeSourceSha256FromFile(string fullAssetPath)
    {
        var parsed = UnityComputeAssetParser.ParseFile(fullAssetPath);
        return parsed.SourceSha256;
    }

    private static void WriteBindings(
        Utf8JsonWriter writer,
        string propName,
        IEnumerable<(string Name, int BindPoint, int SamplerBindPoint, int TexDimension)> items)
    {
        writer.WriteStartArray(propName);
        foreach (var (itemName, bindPoint, samplerBindPoint, texDimension) in items)
        {
            writer.WriteStartObject();
            writer.WriteString("name", itemName);
            writer.WriteNumber("bindPoint", bindPoint);
            writer.WriteNumber("samplerBindPoint", samplerBindPoint);
            writer.WriteNumber("texDimension", texDimension);
            writer.WriteEndObject();
        }

        writer.WriteEndArray();
    }
}
