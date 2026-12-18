using System.Text.RegularExpressions;
using JetBrains.Annotations;

namespace Sfm.Tools.Services.Unity;

[UsedImplicitly(ImplicitUseTargetFlags.WithMembers)]
public sealed record UnityLogError(string Code, int Count, List<string> Samples);

[UsedImplicitly(ImplicitUseTargetFlags.WithMembers)]
public sealed record UnityLogParseResult(
    string LogPath,
    int TotalErrors,
    int TotalWarnings,
    List<UnityLogError> ErrorsByCode);

public interface IUnityCompileLogParser
{
    UnityLogParseResult Parse(string logPath);
}

internal sealed partial class UnityCompileLogParser : IUnityCompileLogParser
{
    [GeneratedRegex(@"error\s+(CS\d+):\s*(.*)$")]
    private static partial Regex CompilerErrorRegex();

    [GeneratedRegex(@"warning\s+CS\d+:")]
    private static partial Regex CompilerWarningRegex();

    public UnityLogParseResult Parse(string logPath)
    {
        if (!File.Exists(logPath))
            throw new FileNotFoundException($"Unity log file not found: '{logPath}'.", logPath);

        var totalErrors = 0;
        var totalWarnings = 0;
        var byCode = new Dictionary<string, (int Count, List<string> Samples)>(StringComparer.Ordinal);

        foreach (var rawLine in File.ReadLines(logPath))
        {
            var line = rawLine.TrimEnd('\r');
            var errMatch = CompilerErrorRegex().Match(line);
            if (errMatch.Success)
            {
                totalErrors++;
                var code = errMatch.Groups[1].Value;
                if (!byCode.TryGetValue(code, out var bucket))
                    bucket = (0, new List<string>());

                if (bucket.Samples.Count < 5)
                    bucket.Samples.Add(line);
                byCode[code] = (bucket.Count + 1, bucket.Samples);
                continue;
            }

            if (CompilerWarningRegex().IsMatch(line))
                totalWarnings++;
        }

        var errors = byCode
            .OrderByDescending(kv => kv.Value.Count)
            .ThenBy(kv => kv.Key, StringComparer.Ordinal)
            .Select(kv => new UnityLogError(kv.Key, kv.Value.Count, kv.Value.Samples))
            .ToList();

        return new UnityLogParseResult(logPath, totalErrors, totalWarnings, errors);
    }
}
