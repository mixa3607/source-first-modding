using System.Buffers.Binary;
using System.Net.Sockets;

namespace Sfm.UnityShaderCompiler.Wire;

internal sealed class UscSocketChannel
{
    private const int DefaultTimeoutMs = 30_000;

    private readonly Socket _socket;
    private readonly byte[] _recvBuffer = new byte[65536];
    private int _recvOffset;
    private int _recvCount;

    public UscSocketChannel(Socket socket)
    {
        _socket = socket;
    }

    public void SendAll(ReadOnlySpan<byte> data)
    {
        var sent = 0;
        while (sent < data.Length)
        {
            var written = _socket.Send(data[sent..], SocketFlags.None);
            if (written <= 0)
                throw new IOException("USC socket closed on send.");
            sent += written;
        }
    }

    public void ReadExact(Span<byte> destination, int timeoutMs = DefaultTimeoutMs)
    {
        var filled = 0;
        while (filled < destination.Length)
        {
            var available = _recvCount - _recvOffset;
            if (available > 0)
            {
                var toCopy = Math.Min(available, destination.Length - filled);
                _recvBuffer.AsSpan(_recvOffset, toCopy).CopyTo(destination[filled..]);
                _recvOffset += toCopy;
                filled += toCopy;
                continue;
            }

            _socket.ReceiveTimeout = timeoutMs;
            _recvOffset = 0;
            _recvCount = _socket.Receive(_recvBuffer, 0, _recvBuffer.Length, SocketFlags.None);
            if (_recvCount <= 0)
                throw new EndOfStreamException("USC IPC stream closed unexpectedly.");
        }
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
}
