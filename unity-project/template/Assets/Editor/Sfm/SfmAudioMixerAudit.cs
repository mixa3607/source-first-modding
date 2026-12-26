using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using UnityEditor;
using UnityEngine;

public static class SfmAudioMixerAudit
{
    private const string ZeroGuid = "00000000000000000000000000000000";

    private static readonly HashSet<string> BuiltInAudioMixerEffects = new HashSet<string>(StringComparer.Ordinal)
    {
        "Attenuation",
        "Send",
        "Receive",
        "Duck Volume",
        "Lowpass",
        "Lowpass Simple",
        "Highpass",
        "Highpass Simple",
        "Echo",
        "Flange",
        "Distortion",
        "Normalize",
        "ParamEQ",
        "Pitch Shifter",
        "Chorus",
        "Compressor",
        "SFX Reverb",
    };

    public static int AuditAudioMixers()
    {
        var projectRoot = Path.GetFullPath(Path.Combine(Application.dataPath, ".."));
        bool hasAuthoritativeRegistry;
        var installedEffects = GetInstalledAudioMixerEffects(out hasAuthoritativeRegistry);
        var hasNativePlugins = !hasAuthoritativeRegistry && HasNativeAudioPlugins(projectRoot);

        int mixerCount = 0;
        int hardErrors = 0;

        foreach (var mixerFullPath in EnumerateProjectMixers())
        {
            var assetPath = SfmProjectAudit.GetRelativeUnixPath(projectRoot, mixerFullPath);
            var text = File.ReadAllText(mixerFullPath, Encoding.UTF8);
            if (!text.StartsWith("%YAML", StringComparison.Ordinal))
                continue;

            mixerCount++;
            var split = SplitLinesPreservingFormat(text);
            var parsed = ParseAudioMixerYaml(split.Lines);
            var missingEntries = FindMissingPluginExposedParameters(parsed, installedEffects);

            foreach (var entry in missingEntries)
            {
                if (!hasAuthoritativeRegistry && hasNativePlugins)
                {
                    Debug.LogWarning($"[SfmAudit] WARN AudioMixer '{assetPath}' exposes parameter '{entry.Name}' ({entry.Guid}) on custom audio effect '{entry.EffectName}' (native audio plugin registry unavailable in this environment).");
                }
                else
                {
                    hardErrors++;
                    Debug.LogError($"[SfmAudit] ERROR AudioMixer '{assetPath}' exposes parameter '{entry.Name}' ({entry.Guid}) on missing audio effect plugin '{entry.EffectName}' (causes exposed parameter index shift in builds!)");
                }
            }
        }

        Debug.Log($"[SfmAudit] AudioMixers checked: {mixerCount}, missingPluginExposedParams={hardErrors}");
        return hardErrors;
    }

    public static void RepairAudioMixers()
    {
        var projectRoot = Path.GetFullPath(Path.Combine(Application.dataPath, ".."));
        bool hasAuthoritativeRegistry;
        var installedEffects = GetInstalledAudioMixerEffects(out hasAuthoritativeRegistry);
        var hasNativePlugins = !hasAuthoritativeRegistry && HasNativeAudioPlugins(projectRoot);

        int mixersChecked = 0;
        int mixersRepaired = 0;
        int paramsRemoved = 0;

        foreach (var mixerFullPath in EnumerateProjectMixers())
        {
            var assetPath = SfmProjectAudit.GetRelativeUnixPath(projectRoot, mixerFullPath);
            var text = File.ReadAllText(mixerFullPath, Encoding.UTF8);
            if (!text.StartsWith("%YAML", StringComparison.Ordinal))
                continue;

            mixersChecked++;
            var split = SplitLinesPreservingFormat(text);
            var parsed = ParseAudioMixerYaml(split.Lines);
            var missingEntries = FindMissingPluginExposedParameters(parsed, installedEffects);
            if (missingEntries.Count == 0)
                continue;

            if (!hasAuthoritativeRegistry && hasNativePlugins)
            {
                foreach (var entry in missingEntries)
                {
                    Debug.LogWarning($"[SfmRepairAudioMixers] SKIP '{assetPath}' parameter '{entry.Name}' ({entry.Guid}) on '{entry.EffectName}' because native audio plugin registry is unavailable while AudioPlugin binaries exist.");
                }
                continue;
            }

            var updatedLines = RemoveExposedParameterEntries(split.Lines, parsed.ExposedBlocks, missingEntries);
            var updatedText = JoinLinesPreservingFormat(updatedLines, split.Newline, split.TrailingNewline);
            File.WriteAllText(mixerFullPath, updatedText, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));

            mixersRepaired++;
            paramsRemoved += missingEntries.Count;
            foreach (var entry in missingEntries)
            {
                Debug.Log($"[SfmRepairAudioMixers] Removed exposed parameter '{entry.Name}' ({entry.Guid}) targeting missing audio effect plugin '{entry.EffectName}' from '{assetPath}'.");
            }
        }

        if (mixersRepaired > 0)
            AssetDatabase.Refresh();

        Debug.Log($"[SfmRepairAudioMixers] Done: mixersChecked={mixersChecked}, repairedMixers={mixersRepaired}, removedExposedParams={paramsRemoved}");
        if (SfmBuildTools.IsBatchMode)
            EditorApplication.Exit(0);
    }

    private static IEnumerable<string> EnumerateProjectMixers()
    {
        var assetsDir = Application.dataPath;
        if (!Directory.Exists(assetsDir))
            return Enumerable.Empty<string>();

        var results = new List<string>();
        var pending = new Stack<string>();
        pending.Push(assetsDir);

        while (pending.Count > 0)
        {
            var dir = pending.Pop();
            foreach (var file in Directory.EnumerateFiles(dir, "*.mixer", SearchOption.TopDirectoryOnly))
            {
                var name = Path.GetFileName(file);
                if (!string.IsNullOrEmpty(name) && !name.StartsWith(".", StringComparison.Ordinal))
                    results.Add(file);
            }

            foreach (var sub in Directory.EnumerateDirectories(dir))
            {
                var name = Path.GetFileName(sub);
                if (string.IsNullOrEmpty(name)
                    || name.StartsWith(".", StringComparison.Ordinal)
                    || name.EndsWith("~", StringComparison.Ordinal))
                {
                    continue;
                }
                pending.Push(sub);
            }
        }

        results.Sort(StringComparer.OrdinalIgnoreCase);
        return results;
    }

    private static HashSet<string> GetInstalledAudioMixerEffects(out bool hasAuthoritativeRegistry)
    {
        var effects = new HashSet<string>(BuiltInAudioMixerEffects, StringComparer.Ordinal);
        hasAuthoritativeRegistry = false;

        try
        {
            var defType = typeof(Editor).Assembly.GetType("UnityEditor.Audio.MixerEffectDefinitions");
            if (defType == null)
                return effects;

            var getList = defType.GetMethod("GetEffectList", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic);
            var refresh = defType.GetMethod("Refresh", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic);
            if (getList == null)
                return effects;

            var list = getList.Invoke(null, null) as string[];
            if ((list == null || list.Length <= 4) && refresh != null)
            {
                refresh.Invoke(null, null);
                list = getList.Invoke(null, null) as string[];
            }

            if (list != null && list.Length > 0)
            {
                foreach (var name in list)
                {
                    if (!string.IsNullOrEmpty(name))
                        effects.Add(name);
                }

                // Unity always registers 4 built-in routing effects (Attenuation, Send, Receive, Duck Volume)
                // before querying native FMOD DSPs and loaded native audio plugins.
                if (list.Length > 4)
                    hasAuthoritativeRegistry = true;
            }
        }
        catch
        {
            // Fall back to BuiltInAudioMixerEffects.
        }

        return effects;
    }

    private static bool HasNativeAudioPlugins(string projectRoot)
    {
        var roots = new[]
        {
            Path.Combine(projectRoot, "Assets"),
            Path.Combine(projectRoot, "Packages"),
            Path.Combine(projectRoot, "Library", "PackageCache"),
        };

        foreach (var root in roots)
        {
            if (!Directory.Exists(root)) continue;

            var pending = new Stack<string>();
            pending.Push(root);
            while (pending.Count > 0)
            {
                var dir = pending.Pop();
                foreach (var file in Directory.EnumerateFiles(dir, "AudioPlugin*", SearchOption.TopDirectoryOnly))
                {
                    var fileName = Path.GetFileName(file);
                    if (string.IsNullOrEmpty(fileName) || fileName.StartsWith(".", StringComparison.Ordinal))
                        continue;

                    var ext = Path.GetExtension(file);
                    if (string.Equals(ext, ".dll", StringComparison.OrdinalIgnoreCase)
                        || string.Equals(ext, ".so", StringComparison.OrdinalIgnoreCase)
                        || string.Equals(ext, ".dylib", StringComparison.OrdinalIgnoreCase)
                        || string.Equals(ext, ".bundle", StringComparison.OrdinalIgnoreCase))
                    {
                        return true;
                    }
                }

                foreach (var sub in Directory.EnumerateDirectories(dir))
                {
                    var name = Path.GetFileName(sub);
                    if (string.IsNullOrEmpty(name)
                        || name.StartsWith(".", StringComparison.Ordinal)
                        || name.EndsWith("~", StringComparison.Ordinal))
                    {
                        continue;
                    }

                    if (name.StartsWith("AudioPlugin", StringComparison.OrdinalIgnoreCase)
                        && name.EndsWith(".bundle", StringComparison.OrdinalIgnoreCase))
                    {
                        return true;
                    }

                    pending.Push(sub);
                }
            }
        }

        return false;
    }

    private sealed class ExposedParameterBlock
    {
        public int HeaderLine;
        public List<ExposedParameterEntry> Entries = new List<ExposedParameterEntry>();
    }

    private sealed class ExposedParameterEntry
    {
        public string Guid;
        public string Name;
        public int StartLine;
        public int EndLine;
        public string EffectName;
    }

    private sealed class ParsedAudioMixer
    {
        public List<ExposedParameterBlock> ExposedBlocks = new List<ExposedParameterBlock>();
        public Dictionary<string, string> ParamGuidToEffect = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
    }

    private static ParsedAudioMixer ParseAudioMixerYaml(string[] lines)
    {
        var result = new ParsedAudioMixer();
        int docClassId = 0;

        for (int i = 0; i < lines.Length; i++)
        {
            var line = lines[i];
            if (line.StartsWith("--- !u!", StringComparison.Ordinal))
            {
                docClassId = ParseUnityClassId(line);
                continue;
            }

            if (docClassId == 241)
            {
                if (string.Equals(line.Trim(), "m_ExposedParameters:", StringComparison.Ordinal))
                {
                    var block = new ExposedParameterBlock { HeaderLine = i };
                    int baseIndent = CountLeadingSpaces(line);
                    int itemIndent = -1;
                    int lastContentLine = -1;
                    int j = i + 1;
                    ExposedParameterEntry current = null;

                    while (j < lines.Length)
                    {
                        var cur = lines[j];
                        if (cur.StartsWith("--- ", StringComparison.Ordinal))
                            break;

                        var trimmed = cur.Trim();
                        if (trimmed.Length == 0 || trimmed.StartsWith("#", StringComparison.Ordinal))
                        {
                            j++;
                            continue;
                        }

                        int indent = CountLeadingSpaces(cur);
                        bool isSeqItem = trimmed == "-" || trimmed.StartsWith("- ", StringComparison.Ordinal);

                        if (indent < baseIndent)
                            break;

                        if (itemIndent < 0)
                        {
                            if (!isSeqItem)
                                break;
                            itemIndent = indent;
                        }
                        else if (indent < itemIndent || (indent == itemIndent && !isSeqItem))
                        {
                            break;
                        }

                        if (indent == itemIndent && isSeqItem)
                        {
                            if (current != null)
                            {
                                current.EndLine = lastContentLine;
                                block.Entries.Add(current);
                            }
                            current = new ExposedParameterEntry { StartLine = j, EndLine = j };
                            lastContentLine = j;
                            if (trimmed.Length > 1)
                                ParseExposedParamKeyValue(trimmed.Substring(1).Trim(), current);
                        }
                        else if (current != null && indent > itemIndent)
                        {
                            ParseExposedParamKeyValue(trimmed, current);
                            lastContentLine = j;
                            current.EndLine = lastContentLine;
                        }

                        j++;
                    }

                    if (current != null)
                    {
                        current.EndLine = lastContentLine;
                        block.Entries.Add(current);
                    }

                    result.ExposedBlocks.Add(block);
                    i = j - 1;
                }
            }
            else if (docClassId == 244)
            {
                int docEnd = i;
                while (docEnd < lines.Length && !lines[docEnd].StartsWith("--- ", StringComparison.Ordinal))
                    docEnd++;

                string effectName = null;
                var effectGuids = new List<string>();

                for (int k = i; k < docEnd; k++)
                {
                    var trimmed = lines[k].Trim();
                    if (trimmed.Length == 0 || trimmed.StartsWith("#", StringComparison.Ordinal))
                        continue;

                    if (trimmed.StartsWith("- ", StringComparison.Ordinal))
                        trimmed = trimmed.Substring(2).TrimStart();

                    string parsedName;
                    string mixGuid;
                    string paramGuid;
                    if (TryReadYamlScalar(trimmed, "m_EffectName:", out parsedName))
                    {
                        effectName = parsedName;
                    }
                    else if (TryReadYamlScalar(trimmed, "m_MixLevel:", out mixGuid))
                    {
                        if (IsNonZeroGuid(mixGuid))
                            effectGuids.Add(mixGuid);
                    }
                    else if (TryReadYamlScalar(trimmed, "m_GUID:", out paramGuid))
                    {
                        if (IsNonZeroGuid(paramGuid))
                            effectGuids.Add(paramGuid);
                    }
                }

                if (!string.IsNullOrEmpty(effectName))
                {
                    foreach (var g in effectGuids)
                    {
                        result.ParamGuidToEffect[g] = effectName;
                    }
                }

                i = docEnd - 1;
            }
        }

        return result;
    }

    private static List<ExposedParameterEntry> FindMissingPluginExposedParameters(
        ParsedAudioMixer parsed,
        HashSet<string> installedEffects)
    {
        var missing = new List<ExposedParameterEntry>();
        foreach (var block in parsed.ExposedBlocks)
        {
            foreach (var entry in block.Entries)
            {
                if (string.IsNullOrEmpty(entry.Guid))
                    continue;
                string effectName;
                if (!parsed.ParamGuidToEffect.TryGetValue(entry.Guid, out effectName))
                    continue;
                if (installedEffects.Contains(effectName))
                    continue;

                entry.EffectName = effectName;
                missing.Add(entry);
            }
        }
        return missing;
    }

    private static List<string> RemoveExposedParameterEntries(
        string[] lines,
        List<ExposedParameterBlock> blocks,
        List<ExposedParameterEntry> toRemove)
    {
        var removeSet = new HashSet<ExposedParameterEntry>(toRemove);
        var skipLine = new bool[lines.Length];
        var emptyHeaderLines = new HashSet<int>();

        foreach (var block in blocks)
        {
            int removedInBlock = 0;
            foreach (var entry in block.Entries)
            {
                if (!removeSet.Contains(entry))
                    continue;
                removedInBlock++;
                for (int lineIdx = entry.StartLine; lineIdx <= entry.EndLine; lineIdx++)
                {
                    skipLine[lineIdx] = true;
                }
            }

            if (block.Entries.Count > 0 && removedInBlock == block.Entries.Count)
                emptyHeaderLines.Add(block.HeaderLine);
        }

        var output = new List<string>(lines.Length);
        for (int i = 0; i < lines.Length; i++)
        {
            if (skipLine[i])
                continue;
            if (emptyHeaderLines.Contains(i))
            {
                var indent = new string(' ', CountLeadingSpaces(lines[i]));
                output.Add(indent + "m_ExposedParameters: []");
            }
            else
            {
                output.Add(lines[i]);
            }
        }

        return output;
    }

    private static int ParseUnityClassId(string docHeaderLine)
    {
        const string prefix = "--- !u!";
        int start = prefix.Length;
        int end = start;
        while (end < docHeaderLine.Length && char.IsDigit(docHeaderLine[end]))
            end++;
        int id;
        return end > start && int.TryParse(docHeaderLine.Substring(start, end - start), out id) ? id : 0;
    }

    private static void ParseExposedParamKeyValue(string trimmed, ExposedParameterEntry entry)
    {
        string guid;
        string name;
        if (TryReadYamlScalar(trimmed, "guid:", out guid))
            entry.Guid = guid;
        else if (TryReadYamlScalar(trimmed, "name:", out name))
            entry.Name = name;
    }

    private static bool TryReadYamlScalar(string trimmedLine, string keyWithColon, out string value)
    {
        if (!trimmedLine.StartsWith(keyWithColon, StringComparison.Ordinal))
        {
            value = null;
            return false;
        }

        value = UnquoteYamlScalar(trimmedLine.Substring(keyWithColon.Length).Trim());
        return true;
    }

    private static string UnquoteYamlScalar(string raw)
    {
        if (raw.Length >= 2)
        {
            if (raw[0] == '\'' && raw[raw.Length - 1] == '\'')
                return raw.Substring(1, raw.Length - 2).Replace("''", "'");
            if (raw[0] == '"' && raw[raw.Length - 1] == '"')
                return raw.Substring(1, raw.Length - 2).Replace("\\\"", "\"").Replace("\\\\", "\\");
        }
        return raw;
    }

    private static bool IsNonZeroGuid(string value) =>
        !string.IsNullOrEmpty(value) && !string.Equals(value, ZeroGuid, StringComparison.Ordinal);

    private static int CountLeadingSpaces(string line)
    {
        int count = 0;
        while (count < line.Length && line[count] == ' ')
            count++;
        return count;
    }

    private sealed class SplitLinesResult
    {
        public string[] Lines;
        public string Newline;
        public bool TrailingNewline;
    }

    private static SplitLinesResult SplitLinesPreservingFormat(string text)
    {
        var newline = text.Contains("\r\n") ? "\r\n" : "\n";
        var trailingNewline = text.EndsWith("\n", StringComparison.Ordinal);
        var normalized = text.Replace("\r\n", "\n");
        if (trailingNewline)
            normalized = normalized.Substring(0, normalized.Length - 1);
        var lines = normalized.Length == 0 ? Array.Empty<string>() : normalized.Split('\n');
        return new SplitLinesResult { Lines = lines, Newline = newline, TrailingNewline = trailingNewline };
    }

    private static string JoinLinesPreservingFormat(List<string> lines, string newline, bool trailingNewline)
    {
        var joined = string.Join(newline, lines);
        return trailingNewline ? joined + newline : joined;
    }
}
