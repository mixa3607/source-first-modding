using System.Globalization;
using CliWrap;
using CliWrap.Buffered;

namespace Sfm.Tools.Commands.GameProfiles.Handlers;

internal sealed record FileMetadata(string Identity, ulong Links, long Size, long ModifiedUnixNanoseconds);

internal sealed class FileMetadataReader
{
    private const long NanosecondsPerSecond = 1_000_000_000L;

    public Dictionary<string, FileMetadata> Read(IEnumerable<string> paths)
    {
        var metadata = new Dictionary<string, FileMetadata>(StringComparer.Ordinal);
        // Bound the argument list; output contains metadata only, never file names.
        foreach (var batch in paths.Distinct(StringComparer.Ordinal).Chunk(256))
        {
            var result = Cli.Wrap("stat")
                .WithArguments(["--printf", "%d:%i %h %s %Y %y\n", "--", .. batch,])
                .ExecuteBufferedAsync()
                .Task.GetAwaiter().GetResult();
            var lines = result.StandardOutput.Split('\n', StringSplitOptions.RemoveEmptyEntries);
            for (var i = 0; i < batch.Length; i++)
            {
                var fields = lines[i].Split(' ', 5);
                metadata.Add(batch[i], new FileMetadata(fields[0],
                    ulong.Parse(fields[1], CultureInfo.InvariantCulture),
                    long.Parse(fields[2], CultureInfo.InvariantCulture),
                    ParseUnixNanoseconds(fields[3], fields[4])));
            }
        }

        return metadata;
    }

    private static long ParseUnixNanoseconds(string unixSecondsToken, string humanTimestamp)
    {
        var seconds = long.Parse(unixSecondsToken, CultureInfo.InvariantCulture);
        var nanoseconds = 0L;
        var dotIndex = humanTimestamp.IndexOf('.');
        if (dotIndex >= 0)
        {
            var start = dotIndex + 1;
            var end = start;
            while (end < humanTimestamp.Length && char.IsAsciiDigit(humanTimestamp[end]))
            {
                end++;
            }

            if (end > start)
            {
                var fraction = humanTimestamp[start..end];
                var padded = fraction.Length >= 9 ? fraction[..9] : fraction.PadRight(9, '0');
                nanoseconds = long.Parse(padded, CultureInfo.InvariantCulture);
            }
        }

        return checked(seconds * NanosecondsPerSecond + nanoseconds);
    }
}
