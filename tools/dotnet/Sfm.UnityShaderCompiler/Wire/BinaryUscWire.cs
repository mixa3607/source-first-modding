using System.Buffers.Binary;
using System.Text;

namespace Sfm.UnityShaderCompiler.Wire;

/// <summary>
/// Wire codec for UnityShaderCompiler protocol v2 (magic 0x0C0BD1E4 / 202101220).
/// Strictly typed framing without any timing heuristics:
/// - Int32 / UInt32 / Bool: [uint32 LE magic][4 bytes LE]
/// - UInt64: [uint32 LE magic][8 bytes LE]
/// - String / Buffer: [uint32 LE magic][uint64 LE length][bytes]
/// </summary>
internal sealed class BinaryUscWire
{
    private const ulong MaxPayloadLength = 1ul << 28;

    private readonly UscSocketChannel _channel;

    public BinaryUscWire(UscSocketChannel channel)
    {
        _channel = channel;
    }

    public void WriteInt(int value)
    {
        Span<byte> frame = stackalloc byte[8];
        BinaryPrimitives.WriteUInt32LittleEndian(frame[..4], UscWireMagic.BinaryV2);
        BinaryPrimitives.WriteInt32LittleEndian(frame[4..8], value);
        _channel.SendAll(frame);
    }

    public void WriteUInt(uint value)
    {
        Span<byte> frame = stackalloc byte[8];
        BinaryPrimitives.WriteUInt32LittleEndian(frame[..4], UscWireMagic.BinaryV2);
        BinaryPrimitives.WriteUInt32LittleEndian(frame[4..8], value);
        _channel.SendAll(frame);
    }

    public void WriteBool(bool value) => WriteUInt(value ? 1u : 0u);

    public void WriteUInt64(ulong value)
    {
        Span<byte> frame = stackalloc byte[12];
        BinaryPrimitives.WriteUInt32LittleEndian(frame[..4], UscWireMagic.BinaryV2);
        BinaryPrimitives.WriteUInt64LittleEndian(frame[4..12], value);
        _channel.SendAll(frame);
    }

    public void WriteString(string value)
    {
        var bytes = Encoding.UTF8.GetBytes(value);
        WriteBuffer(bytes);
    }

    public void WriteBuffer(ReadOnlySpan<byte> data)
    {
        Span<byte> header = stackalloc byte[12];
        BinaryPrimitives.WriteUInt32LittleEndian(header[..4], UscWireMagic.BinaryV2);
        BinaryPrimitives.WriteUInt64LittleEndian(header[4..12], (ulong)data.Length);
        _channel.SendAll(header);
        if (data.Length > 0)
            _channel.SendAll(data);
    }

    public void WriteStringList(IReadOnlyList<string> values)
    {
        WriteInt(values.Count);
        foreach (var item in values)
            WriteString(item);
    }

    public int ReadInt()
    {
        _channel.ReadMagic(UscWireMagic.BinaryV2);
        Span<byte> buf = stackalloc byte[4];
        _channel.ReadExact(buf);
        return BinaryPrimitives.ReadInt32LittleEndian(buf);
    }

    public uint ReadUInt()
    {
        _channel.ReadMagic(UscWireMagic.BinaryV2);
        Span<byte> buf = stackalloc byte[4];
        _channel.ReadExact(buf);
        return BinaryPrimitives.ReadUInt32LittleEndian(buf);
    }

    public ulong ReadUInt64()
    {
        _channel.ReadMagic(UscWireMagic.BinaryV2);
        Span<byte> buf = stackalloc byte[8];
        _channel.ReadExact(buf);
        return BinaryPrimitives.ReadUInt64LittleEndian(buf);
    }

    public byte[] ReadBuffer()
    {
        _channel.ReadMagic(UscWireMagic.BinaryV2);
        Span<byte> lenBuf = stackalloc byte[8];
        _channel.ReadExact(lenBuf);
        var length = BinaryPrimitives.ReadUInt64LittleEndian(lenBuf);
        if (length > MaxPayloadLength)
            throw new InvalidDataException($"USC v2 implausible payload length: {length}");
        if (length == 0)
            return [];

        var payload = new byte[length];
        _channel.ReadExact(payload);
        return payload;
    }

    public string ReadString() => Encoding.UTF8.GetString(ReadBuffer());
}
