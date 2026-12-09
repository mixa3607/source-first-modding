using System.Globalization;
using CliWrap;
using CliWrap.Buffered;

namespace Sfm.Tools.Commands.GameProfiles.Handlers;

internal sealed record FileMetadata(string Identity, ulong Links, long Size, string Modified);

internal sealed class FileMetadataReader
{
    public Dictionary<string, FileMetadata> Read(IEnumerable<string> paths)
    {
        var metadata = new Dictionary<string, FileMetadata>(StringComparer.Ordinal);
        // Bound the argument list; output contains metadata only, never file names.
        foreach (var batch in paths.Distinct(StringComparer.Ordinal).Chunk(256))
        {
            var result = Cli.Wrap("stat")
                .WithArguments(["--printf", "%d:%i %h %s %y\n", "--", .. batch,])
                .ExecuteBufferedAsync()
                .Task.GetAwaiter().GetResult();
            var lines = result.StandardOutput.Split('\n', StringSplitOptions.RemoveEmptyEntries);
            for (var i = 0; i < batch.Length; i++)
            {
                var fields = lines[i].Split(' ', 4);
                metadata.Add(batch[i], new FileMetadata(fields[0],
                    ulong.Parse(fields[1], CultureInfo.InvariantCulture),
                    long.Parse(fields[2], CultureInfo.InvariantCulture), fields[3]));
            }
        }

        return metadata;
    }
}
