using System.Buffers.Binary;
using System.Net.Sockets;

namespace Sfm.UnityShaderCompiler.Wire;

internal sealed class UscSocketChannel : IDisposable
{
    private const int DefaultTimeoutMs = 30_000;
    private const int BufferSize = 65536;

    private readonly NetworkStream _networkStream;
    private readonly BufferedStream _stream;

    public UscSocketChannel(Socket socket)
    {
        _networkStream = new NetworkStream(socket, ownsSocket: false)
        {
            ReadTimeout = DefaultTimeoutMs,
            WriteTimeout = DefaultTimeoutMs,
        };
        _stream = new BufferedStream(_networkStream, BufferSize);
    }

    public void Write(ReadOnlySpan<byte> data)
    {
        _stream.Write(data);
    }

    public void Flush()
    {
        _stream.Flush();
    }

    public void ReadExact(Span<byte> destination, int timeoutMs = DefaultTimeoutMs)
    {
        if (_networkStream.ReadTimeout != timeoutMs)
            _networkStream.ReadTimeout = timeoutMs;
        _stream.ReadExactly(destination);
    }

    public uint ReadMagic(uint expectedMagic)
    {
        Span<byte> header = stackalloc byte[4];
        ReadExact(header);
        var actual = BinaryPrimitives.ReadUInt32LittleEndian(header);
        if (actual != expectedMagic)
            throw new InvalidDataException($"USC bad magic: expected 0x{expectedMagic:X8}, got 0x{actual:X8}.");
        return actual;
    }

    public void Dispose()
    {
        _stream.Dispose();
        _networkStream.Dispose();
    }
}
