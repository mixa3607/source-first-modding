namespace Sfm.Common.Services.Serialization;

public interface ISerializationService
{
    T Deserialize<T>(string input, SerializationFormat format = SerializationFormat.Auto);

    /// <summary>
    ///     Serializes <paramref name="data" /> as JSON without leading or trailing whitespace or a trailing newline.
    /// </summary>
    string Serialize(object data);
}
