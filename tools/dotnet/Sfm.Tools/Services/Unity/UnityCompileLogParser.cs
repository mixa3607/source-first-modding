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

internal sealed partial class UnityCompileLogParser
{
    [GeneratedRegex(@"error\s+(CS\d+):\s*(.*)$")]
    private static partial Regex CompilerErrorRegex();

    [GeneratedRegex(@"(?:Assembly has reference to non-existent assembly\b|Assembly '[^']+' has cyclic references\b|Assembly with name '[^']+' already exists\b|Assembly definition file '[^']+' has invalid\b|(?:PrecompiledAssembly|AssemblyDefinition)Exception:)")]
    private static partial Regex AssemblyDefinitionErrorRegex();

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
                RecordError(byCode, errMatch.Groups[1].Value, line, ref totalErrors);
                continue;
            }

            if (AssemblyDefinitionErrorRegex().IsMatch(line))
            {
                RecordError(byCode, "ASMDEF", line, ref totalErrors);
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

    private static void RecordError(
        Dictionary<string, (int Count, List<string> Samples)> byCode,
        string code,
        string line,
        ref int totalErrors)
    {
        totalErrors++;
        if (!byCode.TryGetValue(code, out var bucket))
            bucket = (0, new List<string>());

        if (bucket.Samples.Count < 5)
            bucket.Samples.Add(line);
        byCode[code] = (bucket.Count + 1, bucket.Samples);
    }
}
