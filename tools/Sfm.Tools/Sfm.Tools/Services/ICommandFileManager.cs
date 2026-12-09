using System.Text;

namespace Sfm.Tools.Services;

public interface ICommandFileManager
{
    string ReadString(string input, Encoding? encoding = null);
    byte[] ReadBytes(string input);

    /// <summary>
    ///     Writes <paramref name="dataString" /> followed by <see cref="Environment.NewLine" /> to <paramref name="output" />,
    ///     or to stdout when <paramref name="output" /> starts with <c>-</c>.
    /// </summary>
    void Write(string dataString, string output, bool overrideOutput = false, Encoding? encoding = null);

    void Write(ReadOnlySpan<byte> dataBytes, string output, bool overrideOutput);
}
