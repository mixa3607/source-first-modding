using System.Buffers.Binary;
using System.Globalization;
using System.Text;

namespace Sfm.UnityShaderCompiler.Wire;

/// <summary>
/// Wire codec for UnityShaderCompiler protocol v1 (magic 0x0C02C4E6 / 201508070).
/// Every frame is [uint32 LE magic][uint32 LE length][bytes]; integers and booleans are ASCII-encoded strings.
/// </summary>
internal sealed class AsciiUscWire(UscSocketChannel channel) : IUscWire
{
    private const uint MaxPayloadLength = 1u << 28;
    private readonly UscSocketChannel _channel = channel;

    public void WriteString(string value) => WriteBuffer(Encoding.UTF8.GetBytes(value));

    private void WriteBuffer(ReadOnlySpan<byte> data)
    {
        Span<byte> header = stackalloc byte[8];
        BinaryPrimitives.WriteUInt32LittleEndian(header[..4], UscWireMagic.AsciiV1);
        BinaryPrimitives.WriteUInt32LittleEndian(header[4..8], (uint)data.Length);
        _channel.Write(header);
        if (data.Length > 0)
            _channel.Write(data);
    }

    public void WriteInt(int value) => WriteString(value.ToString(CultureInfo.InvariantCulture));

    public void WriteUInt(uint value) => WriteString(value.ToString(CultureInfo.InvariantCulture));

    public void WriteUInt64(ulong value) =>
        throw new NotSupportedException("USC ASCII v1 wire protocol does not support 64-bit integer frames.");

    public void WriteBool(bool value) => WriteString(value ? "1" : "0");

    public void WriteStringList(IReadOnlyList<string> values)
    {
        WriteInt(values.Count);
        foreach (var item in values)
            WriteString(item);
    }

    public void Flush() => _channel.Flush();

    public byte[] ReadBuffer()
    {
        _channel.ReadMagic(UscWireMagic.AsciiV1);
        Span<byte> lenBuf = stackalloc byte[4];
        _channel.ReadExact(lenBuf);
        var length = BinaryPrimitives.ReadUInt32LittleEndian(lenBuf);
        if (length > MaxPayloadLength)
            throw new InvalidDataException($"USC v1 implausible payload length: {length}");
        if (length == 0)
            return [];

        var payload = new byte[length];
        _channel.ReadExact(payload);
        return payload;
    }

    public string ReadString() => Encoding.UTF8.GetString(ReadBuffer());

    public int ReadInt() => int.Parse(ReadString(), NumberStyles.Integer, CultureInfo.InvariantCulture);

    public uint ReadUInt() => uint.Parse(ReadString(), NumberStyles.Integer, CultureInfo.InvariantCulture);

    public ulong ReadUInt64() =>
        throw new NotSupportedException("USC ASCII v1 wire protocol does not support 64-bit integer frames.");
}
