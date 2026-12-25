using System.Buffers;
using System.Security.Cryptography;
using System.Text.Json;

namespace Sfm.Tools.Services.Unity.Shaders;

internal static class UnityShaderHash
{
    private static readonly string[] ContentProperties =
    [
        "m_ParsedForm",
        "m_Platforms",
        "m_Offsets",
        "m_CompressedLengths",
        "m_DecompressedLengths",
        "m_CompressedBlob",
        "m_StageCounts",
    ];

    private static readonly HashSet<string> VolatileMetadataProperties = new(StringComparer.Ordinal)
    {
        "m_EditorDataHash",
        "m_GpuProgramID",
    };

    public static string ComputeSourceSha256(JsonElement shaderRoot)
    {
        var buffer = new ArrayBufferWriter<byte>(4096);
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            foreach (var prop in ContentProperties)
            {
                if (shaderRoot.TryGetProperty(prop, out var value))
                {
                    writer.WritePropertyName(prop);
                    WriteNormalized(writer, value);
                }
            }

            writer.WriteEndObject();
        }

        return Convert.ToHexStringLower(SHA256.HashData(buffer.WrittenSpan));
    }

    private static void WriteNormalized(Utf8JsonWriter writer, JsonElement element)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.Object:
                writer.WriteStartObject();
                foreach (var prop in element.EnumerateObject())
                {
                    if (VolatileMetadataProperties.Contains(prop.Name))
                        continue;
                    writer.WritePropertyName(prop.Name);
                    WriteNormalized(writer, prop.Value);
                }

                writer.WriteEndObject();
                break;

            case JsonValueKind.Array:
                writer.WriteStartArray();
                foreach (var item in element.EnumerateArray())
                    WriteNormalized(writer, item);
                writer.WriteEndArray();
                break;

            default:
                element.WriteTo(writer);
                break;
        }
    }

    public static string ComputeSourceSha256FromFile(string fullJsonPath)
    {
        using var stream = File.OpenRead(fullJsonPath);
        using var doc = JsonDocument.Parse(stream);
        return ComputeSourceSha256(doc.RootElement);
    }
}
