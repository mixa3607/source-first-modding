using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging;

namespace Sfm.Tools.Commands.Unity;

internal sealed record UnitySerializeRefFixOptions(string ProjectDir, bool DryRun);

internal sealed record UnitySerializeRefFixResult(
    string ProjectDir,
    bool DryRun,
    int FilesScanned,
    int FilesModified,
    int BlocksConverted,
    int EmptyRefIdsRemoved,
    int EntriesConverted);

internal sealed record SerializeRefConvertStats(
    string Content,
    bool Changed,
    int BlocksConverted,
    int EmptyRefIdsRemoved,
    int EntriesConverted);

internal sealed partial class UnitySerializeRefFixService(ILogger<UnitySerializeRefFixService> logger)
{
    [GeneratedRegex(@"^(\s*)references:\s*$")]
    private static partial Regex ReferencesHeaderRegex();

    [GeneratedRegex(@"^(\s*)version:\s*1\s*$")]
    private static partial Regex VersionOneRegex();

    [GeneratedRegex(@"^(\s*)RefIds:\s*\[\s*\]\s*$")]
    private static partial Regex EmptyRefIdsRegex();

    [GeneratedRegex(@"^(\s*)RefIds:\s*$")]
    private static partial Regex RefIdsHeaderRegex();

    [GeneratedRegex(@"^(\s*)-\s+rid:\s*(-?\d+)\s*$")]
    private static partial Regex RidEntryRegex();

    private readonly ILogger<UnitySerializeRefFixService> _logger = logger;

    public UnitySerializeRefFixResult Fix(UnitySerializeRefFixOptions options)
    {
        var projectDir = Path.GetFullPath(options.ProjectDir);
        var assetsDir = Path.Combine(projectDir, "Assets");
        if (!Directory.Exists(assetsDir))
            throw new DirectoryNotFoundException($"Unity project Assets directory not found: '{assetsDir}'.");

        var filesScanned = 0;
        var filesModified = 0;
        var blocksConverted = 0;
        var emptyRemoved = 0;
        var entriesConverted = 0;

        foreach (var fullPath in UnityYamlFileTools.EnumerateYamlFiles(
                     assetsDir, UnityYamlFileTools.SerializeRefExtensions))
        {
            if (UnityYamlFileTools.IsSkippableNonScriptAsset(fullPath))
                continue;

            filesScanned++;
            var original = File.ReadAllText(fullPath, Encoding.UTF8);
            if (!original.Contains("RefIds:", StringComparison.Ordinal))
                continue;

            var stats = ConvertSerializeReferencesYaml(original);
            if (!stats.Changed)
                continue;

            filesModified++;
            blocksConverted += stats.BlocksConverted;
            emptyRemoved += stats.EmptyRefIdsRemoved;
            entriesConverted += stats.EntriesConverted;

            if (!options.DryRun)
                UnityYamlFileTools.WriteFileSafely(projectDir, fullPath, stats.Content);
        }

        _logger.LogInformation(
            "Unity fix-serialize-refs ({Mode}) on '{Project}': scanned={Scanned}, modified={Modified}, blocks={Blocks}, entries={Entries}, emptyRemoved={Empty}",
            options.DryRun ? "dry-run" : "apply",
            projectDir,
            filesScanned,
            filesModified,
            blocksConverted,
            entriesConverted,
            emptyRemoved);

        return new UnitySerializeRefFixResult(
            ProjectDir: projectDir,
            DryRun: options.DryRun,
            FilesScanned: filesScanned,
            FilesModified: filesModified,
            BlocksConverted: blocksConverted,
            EmptyRefIdsRemoved: emptyRemoved,
            EntriesConverted: entriesConverted);
    }

    public static SerializeRefConvertStats ConvertSerializeReferencesYaml(string text)
    {
        var newline = text.Contains("\r\n", StringComparison.Ordinal) ? "\r\n" : "\n";
        var hasTrailingNewline = text.EndsWith('\n');
        var rawLines = text.Replace("\r\n", "\n").Split('\n');
        var count = hasTrailingNewline ? rawLines.Length - 1 : rawLines.Length;

        var output = new List<string>(count);
        var changed = false;
        var blocksConverted = 0;
        var emptyRemoved = 0;
        var entriesConverted = 0;

        var i = 0;
        while (i < count)
        {
            var line = rawLines[i];
            var refMatch = ReferencesHeaderRegex().Match(line);
            if (refMatch.Success && i + 2 < count)
            {
                var refIndent = refMatch.Groups[1].Value.Length;
                var verLine = rawLines[i + 1];
                var verMatch = VersionOneRegex().Match(verLine);
                if (verMatch.Success && verMatch.Groups[1].Value.Length > refIndent)
                {
                    var thirdLine = rawLines[i + 2];
                    var emptyMatch = EmptyRefIdsRegex().Match(thirdLine);
                    if (emptyMatch.Success && emptyMatch.Groups[1].Value.Length == verMatch.Groups[1].Value.Length)
                    {
                        output.Add(line);
                        output.Add(verLine);
                        changed = true;
                        emptyRemoved++;
                        i += 3;
                        continue;
                    }

                    var refIdsMatch = RefIdsHeaderRegex().Match(thirdLine);
                    if (refIdsMatch.Success && refIdsMatch.Groups[1].Value.Length == verMatch.Groups[1].Value.Length)
                    {
                        output.Add(line);
                        output.Add(verLine);

                        var targetIndent = refIdsMatch.Groups[1].Value.Length;
                        var j = i + 3;
                        int? ridIndent = null;
                        var blockEntries = 0;

                        while (j < count)
                        {
                            var cur = rawLines[j];
                            if (string.IsNullOrWhiteSpace(cur))
                            {
                                // Preserve blank lines inside a RefIds block if a subsequent non-blank line continues it.
                                var peek = j + 1;
                                while (peek < count && string.IsNullOrWhiteSpace(rawLines[peek]))
                                    peek++;
                                if (peek < count && ridIndent is not null &&
                                    (CountLeadingSpaces(rawLines[peek]) > ridIndent.Value ||
                                     (CountLeadingSpaces(rawLines[peek]) == ridIndent.Value && RidEntryRegex().IsMatch(rawLines[peek]))))
                                {
                                    output.Add(cur);
                                    j++;
                                    continue;
                                }

                                break;
                            }

                            var curIndent = CountLeadingSpaces(cur);
                            var ridMatch = RidEntryRegex().Match(cur);
                            if (ridMatch.Success && curIndent >= targetIndent &&
                                (ridIndent is null || curIndent == ridIndent.Value))
                            {
                                ridIndent ??= curIndent;
                                var rid = long.Parse(ridMatch.Groups[2].Value, CultureInfo.InvariantCulture);
                                var hex = rid is >= int.MinValue and <= uint.MaxValue
                                    ? unchecked((uint)rid).ToString("x8", CultureInfo.InvariantCulture)
                                    : unchecked((ulong)rid).ToString("x16", CultureInfo.InvariantCulture);
                                output.Add($"{new string(' ', targetIndent)}{hex}:");
                                blockEntries++;
                                j++;
                                continue;
                            }

                            if (ridIndent is not null && curIndent > ridIndent.Value)
                            {
                                var dedent = ridIndent.Value - targetIndent;
                                output.Add(dedent > 0 ? cur[dedent..] : cur);
                                j++;
                                continue;
                            }

                            break;
                        }

                        changed = true;
                        blocksConverted++;
                        entriesConverted += blockEntries;
                        i = j;
                        continue;
                    }
                }
            }

            output.Add(line);
            i++;
        }

        if (!changed)
            return new SerializeRefConvertStats(text, false, 0, 0, 0);

        var rebuilt = string.Join(newline, output) + (hasTrailingNewline ? newline : "");
        return new SerializeRefConvertStats(rebuilt, true, blocksConverted, emptyRemoved, entriesConverted);
    }

    private static int CountLeadingSpaces(string line)
    {
        var count = 0;
        while (count < line.Length && line[count] == ' ')
            count++;
        return count;
    }
}
