namespace Sfm.Tools.Services.Serialization;

public interface ISerializationService
{
    T Deserialize<T>(string jsonString, SerializationFormat format);

    /// <summary>
    ///     Serializes <paramref name="data" /> into the requested format without leading or trailing whitespace or a trailing
    ///     newline.
    /// </summary>
    string Serialize(object data, SerializationFormat format);
}
