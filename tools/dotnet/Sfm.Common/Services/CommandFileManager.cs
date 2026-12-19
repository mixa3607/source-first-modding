using System.Text;
using Microsoft.Extensions.Logging;

namespace Sfm.Common.Services;

public class CommandFileManager(ILogger<CommandFileManager> logger)
{
    private readonly ILogger<CommandFileManager> _logger = logger;

    public string ReadString(string input, Encoding? encoding = null)
    {
        if (!File.Exists(input))
            throw new FileNotFoundException($"File '{input}' does not exist.", input);

        _logger.LogInformation("Reading data from {file}", input);
        return File.ReadAllText(input, encoding ?? Encoding.UTF8);
    }

    public void Write(string dataString, string output, bool overrideOutput = false, Encoding? encoding = null)
    {
        encoding ??= Encoding.UTF8;
        var dataBytes = encoding.GetBytes(dataString + Environment.NewLine);
        if (string.Equals(output, "-", StringComparison.Ordinal))
        {
            _logger.LogInformation("Writing output to {out}", "console");
            using var cout = Console.OpenStandardOutput();
            cout.Write(dataBytes);
            return;
        }

        _logger.LogInformation("Writing output to {out}", output);
        if (File.Exists(output) && !overrideOutput)
            throw new IOException($"File '{output}' already exists.");

        var dir = Path.GetDirectoryName(output);
        if (!string.IsNullOrWhiteSpace(dir))
            Directory.CreateDirectory(dir);

        File.WriteAllBytes(output, dataBytes);
    }
}
