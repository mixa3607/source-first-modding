using System.Text;

namespace Sfm.Common.Services;

public interface ICommandFileManager
{
    string ReadString(string input, Encoding? encoding = null);

    /// <summary>
    ///     Writes <paramref name="dataString" /> followed by <see cref="Environment.NewLine" /> to <paramref name="output" />,
    ///     or to stdout when <paramref name="output" /> equals <c>-</c>.
    /// </summary>
    void Write(string dataString, string output, bool overrideOutput = false, Encoding? encoding = null);
}
