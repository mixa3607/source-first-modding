namespace Sfm.UnityShaderCompiler.Wire;

internal interface IUscWire
{
    void WriteString(string value);

    void WriteInt(int value);

    void WriteUInt(uint value);

    void WriteUInt64(ulong value);

    void WriteBool(bool value);

    void WriteStringList(IReadOnlyList<string> values);

    void Flush();

    byte[] ReadBuffer();

    string ReadString();

    int ReadInt();

    uint ReadUInt();

    ulong ReadUInt64();
}
