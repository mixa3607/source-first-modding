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
                    value.WriteTo(writer);
                }
            }

            writer.WriteEndObject();
        }

        return Convert.ToHexStringLower(SHA256.HashData(buffer.WrittenSpan));
    }

    public static string ComputeSourceSha256FromFile(string fullJsonPath)
    {
        using var stream = File.OpenRead(fullJsonPath);
        using var doc = JsonDocument.Parse(stream);
        return ComputeSourceSha256(doc.RootElement);
    }
}
