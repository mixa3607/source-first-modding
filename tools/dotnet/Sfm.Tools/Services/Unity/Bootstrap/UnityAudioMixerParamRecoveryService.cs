using System.Text;
using JetBrains.Annotations;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.Extensions.Logging;
using Sfm.Common.Services;
using Sfm.Tools.Services.Il2Cpp;
using Sfm.Tools.Services.Unity.Project;
using Sfm.Tools.Services.Unity.Yaml;
using YamlDotNet.RepresentationModel;

namespace Sfm.Tools.Services.Unity.Bootstrap;

[UsedImplicitly(ImplicitUseTargetFlags.WithMembers)]
public sealed record AudioMixerParamRecoveryResult(
    int MixersScanned,
    int MixersModified,
    int ParamsRecovered,
    int ParamsAlreadyNamed,
    int ParamsAmbiguous,
    int ParamsUnresolved);

/// <summary>
/// Recovers real <c>AudioMixer</c> exposed parameter names in <c>Assets/**/*.mixer</c> YAML files.
/// Unity builds store only IEEE CRC-32 hashes of exposed parameter names and AssetRipper synthesizes
/// 7-character ASCII-letter placeholder strings with the same CRC-32 via <c>Crc32Algorithm.Reverse</c>.
/// Matching each placeholder's CRC-32 against C# string literals (decompiled/polished sources and
/// optional <c>il2cpp.sqlite</c> <c>strings</c> table) deterministically restores the original names.
/// </summary>
internal sealed class UnityAudioMixerParamRecoveryService(
    ILogger<UnityAudioMixerParamRecoveryService> logger)
{
    private const int AudioMixerControllerClassId = 241;
    private const int MaxCandidateLength = 256;
    private static readonly HashSet<string> MixerExtensions = new(StringComparer.OrdinalIgnoreCase) { ".mixer" };
    private static readonly HashSet<string> CSharpExtensions = new(StringComparer.OrdinalIgnoreCase) { ".cs" };
    private static readonly uint[] Crc32Table = BuildCrc32Table();

    private readonly ILogger<UnityAudioMixerParamRecoveryService> _logger = logger;

    public AudioMixerParamRecoveryResult RecoverExposedParameterNames(
        string projectDir,
        IReadOnlyList<string> sourceDirs,
        string? il2CppDatabasePath,
        bool dryRun)
    {
        var fullProjectDir = PathSafety.NormalizeDirectoryPath(projectDir);
        var assetsDir = Path.Combine(fullProjectDir, "Assets");
        if (!Directory.Exists(assetsDir))
            return new AudioMixerParamRecoveryResult(0, 0, 0, 0, 0, 0);

        // Load each .mixer YAML once while collecting needed CRC-32 hashes.
        var loadedMixers = LoadMixersAndCollectCrcs(assetsDir, out var neededCrcs);
        if (neededCrcs.Count == 0)
            return new AudioMixerParamRecoveryResult(loadedMixers.Count, 0, 0, 0, 0, 0);

        var candidatesByCrc = CollectCandidateStrings(neededCrcs, sourceDirs, il2CppDatabasePath);

        var mixersModified = 0;
        var recovered = 0;
        var alreadyNamed = 0;
        var ambiguous = 0;
        var unresolved = 0;

        foreach (var (fullPath, yaml, exposedEntries) in loadedMixers)
        {
            var relPath = PathSafety.GetRelativeUnixPath(fullProjectDir, fullPath);
            foreach (var (doc, entry, currentName, crc) in exposedEntries)
            {
                if (!candidatesByCrc.TryGetValue(crc, out var matches) || matches.Count == 0)
                {
                    if (!IsAssetRipperPlaceholder(currentName))
                        alreadyNamed++;
                    else
                        unresolved++;
                    continue;
                }

                if (matches.Contains(currentName))
                {
                    alreadyNamed++;
                    continue;
                }

                if (!IsAssetRipperPlaceholder(currentName))
                {
                    alreadyNamed++;
                    continue;
                }

                if (matches.Count > 1)
                {
                    ambiguous++;
                    _logger.LogWarning(
                        "AudioMixer '{Mixer}' exposed parameter '{Placeholder}' (CRC32 0x{Crc:X8}) matched multiple candidate strings ({Candidates}); leaving unchanged.",
                        relPath,
                        currentName,
                        crc,
                        string.Join(", ", matches.OrderBy(static s => s, StringComparer.Ordinal)));
                    continue;
                }

                entry.Children[new YamlScalarNode("name")] = new YamlScalarNode(matches.First());
                doc.MarkDirty();
                recovered++;
            }

            if (!yaml.IsModified)
                continue;

            mixersModified++;
            if (!dryRun)
                UnityProjectFiles.WriteYamlSafely(fullPath, yaml);
        }

        if (recovered > 0 || ambiguous > 0)
        {
            _logger.LogInformation(
                "AudioMixer exposed parameter recovery ({Mode}): mixers={Mixers}, modified={Modified}, recovered={Recovered}, alreadyNamed={AlreadyNamed}, ambiguous={Ambiguous}, unresolved={Unresolved}",
                dryRun ? "dry-run" : "apply",
                loadedMixers.Count,
                mixersModified,
                recovered,
                alreadyNamed,
                ambiguous,
                unresolved);
        }

        return new AudioMixerParamRecoveryResult(
            loadedMixers.Count,
            mixersModified,
            recovered,
            alreadyNamed,
            ambiguous,
            unresolved);
    }

    public static uint ComputeUnityCrc32(string text)
    {
        var bytes = Encoding.UTF8.GetBytes(text);
        var crc = 0xFFFFFFFFu;
        foreach (var b in bytes)
            crc = Crc32Table[(crc ^ b) & 0xFF] ^ (crc >> 8);
        return ~crc;
    }

    private static bool IsAssetRipperPlaceholder(string name)
    {
        if (name.Length != 7)
            return false;

        foreach (var ch in name)
        {
            if (ch is not ((>= 'A' and <= 'Z') or (>= 'a' and <= 'z')))
                return false;
        }

        return true;
    }

    private static List<LoadedMixer> LoadMixersAndCollectCrcs(string assetsDir, out HashSet<uint> neededCrcs)
    {
        neededCrcs = [];
        var mixers = new List<LoadedMixer>();

        foreach (var mixerPath in FileOps.EnumerateFilesDeterministic(
                     assetsDir, MixerExtensions, skipDotDirs: true, skipBuildDirs: false, skipTildeDirs: true))
        {
            if (!UnityYamlFile.TryLoad(mixerPath, out var yaml) || yaml is null)
                continue;

            var entries = new List<ExposedParamEntry>();
            foreach (var doc in yaml.Documents)
            {
                if (doc.ClassId != AudioMixerControllerClassId)
                    continue;

                if (!UnityYamlNodes.TryGetMapping(doc.Root, "AudioMixerController", out var ctrlMap) ||
                    ctrlMap is null ||
                    !UnityYamlNodes.TryGetSequence(ctrlMap, "m_ExposedParameters", out var exposedSeq) ||
                    exposedSeq is null)
                {
                    continue;
                }

                foreach (var item in exposedSeq.Children)
                {
                    if (item is YamlMappingNode entry &&
                        UnityYamlNodes.TryGetScalar(entry, "name", out var name) &&
                        !string.IsNullOrEmpty(name))
                    {
                        var crc = ComputeUnityCrc32(name);
                        neededCrcs.Add(crc);
                        entries.Add(new ExposedParamEntry(doc, entry, name, crc));
                    }
                }
            }

            mixers.Add(new LoadedMixer(mixerPath, yaml, entries));
        }

        return mixers;
    }

    private Dictionary<uint, HashSet<string>> CollectCandidateStrings(
        HashSet<uint> neededCrcs,
        IReadOnlyList<string> sourceDirs,
        string? il2CppDatabasePath)
    {
        var matches = new Dictionary<uint, HashSet<string>>();

        if (!string.IsNullOrWhiteSpace(il2CppDatabasePath) && File.Exists(il2CppDatabasePath))
        {
            using var index = new Il2CppIndex(il2CppDatabasePath);
            var strings = index.EnumerateStrings(out var hasStringsTable);
            if (!hasStringsTable)
            {
                _logger.LogWarning(
                    "IL2CPP database '{DbPath}' does not contain a 'strings' table; skipping DB string lookup.",
                    il2CppDatabasePath);
            }
            else
            {
                foreach (var value in strings)
                    TryRecordCandidate(value, neededCrcs, matches);
            }
        }

        var visitedDirs = new HashSet<string>(StringComparer.Ordinal);
        foreach (var dir in sourceDirs)
        {
            if (string.IsNullOrWhiteSpace(dir) || !Directory.Exists(dir))
                continue;

            var fullDir = PathSafety.NormalizeDirectoryPath(dir);
            if (!visitedDirs.Add(fullDir))
                continue;

            foreach (var csPath in FileOps.EnumerateFilesDeterministic(
                         fullDir, CSharpExtensions, skipDotDirs: true, skipBuildDirs: true, skipTildeDirs: true))
            {
                var text = File.ReadAllText(csPath);
                if (text.IndexOf('"') < 0)
                    continue;

                foreach (var token in SyntaxFactory.ParseTokens(text))
                {
                    if (!token.IsKind(SyntaxKind.StringLiteralToken) &&
                        !token.IsKind(SyntaxKind.SingleLineRawStringLiteralToken) &&
                        !token.IsKind(SyntaxKind.MultiLineRawStringLiteralToken))
                    {
                        continue;
                    }

                    TryRecordCandidate(token.ValueText, neededCrcs, matches);
                }
            }
        }

        return matches;
    }

    private static void TryRecordCandidate(
        string candidate,
        HashSet<uint> neededCrcs,
        Dictionary<uint, HashSet<string>> matches)
    {
        if (string.IsNullOrEmpty(candidate) || candidate.Length > MaxCandidateLength)
            return;

        if (candidate.AsSpan().IndexOfAny('\r', '\n', '\0') >= 0)
            return;

        var crc = ComputeUnityCrc32(candidate);
        if (!neededCrcs.Contains(crc))
            return;

        if (!matches.TryGetValue(crc, out var set))
        {
            set = new HashSet<string>(StringComparer.Ordinal);
            matches[crc] = set;
        }

        set.Add(candidate);
    }

    private static uint[] BuildCrc32Table()
    {
        var table = new uint[256];
        for (var i = 0u; i < 256u; i++)
        {
            var c = i;
            for (var bit = 0; bit < 8; bit++)
                c = (c & 1u) != 0 ? 0xEDB88320u ^ (c >> 1) : c >> 1;
            table[i] = c;
        }

        return table;
    }

    private sealed record ExposedParamEntry(
        UnityYamlDocument Document,
        YamlMappingNode EntryNode,
        string CurrentName,
        uint Crc);

    private sealed record LoadedMixer(
        string FullPath,
        UnityYamlFile Yaml,
        List<ExposedParamEntry> Entries);
}
