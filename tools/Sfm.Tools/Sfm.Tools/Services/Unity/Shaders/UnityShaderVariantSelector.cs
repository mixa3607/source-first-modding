using System.Text.Json;

namespace Sfm.Tools.Services.Unity.Shaders;

public static class UnityShaderVariantSelector
{
    private static readonly HashSet<string> StandardKeywords = new(StringComparer.Ordinal)
    {
        "FOG_LINEAR", "FOG_EXP", "FOG_EXP2",
        "INSTANCING_ON", "DOTS_INSTANCING_ON",
        "STEREO_INSTANCING_ON", "UNITY_SINGLE_PASS_STEREO",
        "STEREO_MULTIVIEW_ON", "STEREO_CUBEMAP_RENDER_ON",
        "LIGHTMAP_ON", "DIRLIGHTMAP_COMBINED", "LIGHTMAP_SHADOW_MIXING",
        "SHADOWS_SHADOWMASK", "_MAIN_LIGHT_SHADOWS", "_MAIN_LIGHT_SHADOWS_CASCADE",
        "_ADDITIONAL_LIGHTS", "_ADDITIONAL_LIGHTS_VERTEX", "_ADDITIONAL_LIGHT_SHADOWS",
        "_SHADOWS_SOFT", "_SAMPLE_GI", "_SCREEN_SPACE_OCCLUSION",
        "_MIXED_LIGHTING_SUBTRACTIVE", "_CASTING_PUNCTUAL_LIGHT_SHADOW",
        "_FORWARD_PLUS", "_CLUSTER_LIGHT_LOOP",
    };

    private static readonly string[] Pass0KeyBranches =
    [
        "_MAIN_LIGHT_SHADOWS",
        "LIGHTMAP_ON",
        "FOG_EXP2",
        "FOG_LINEAR",
        "_ADDITIONAL_LIGHTS",
        "_FORWARD_PLUS",
    ];

    public static Dictionary<int, string> ReadKeywordLookup(
        JsonElement parsedForm,
        Dictionary<int, string> invNameIndices)
    {
        if (parsedForm.TryGetProperty("m_KeywordNames", out var kwNames) &&
            kwNames.ValueKind == JsonValueKind.Array &&
            kwNames.GetArrayLength() > 0)
        {
            var dict = new Dictionary<int, string>(kwNames.GetArrayLength());
            var i = 0;
            foreach (var item in kwNames.EnumerateArray())
            {
                dict[i++] = item.GetString() ?? $"kw_{i - 1}";
            }

            return dict;
        }

        return invNameIndices;
    }

    public static List<string[]> AnalyzeCoOccurringKeywords(
        JsonElement passElement,
        Dictionary<int, string> keywordLookup)
    {
        var pairs = new HashSet<(string First, string Second)>();

        foreach (var progKey in new[] { "m_ProgVertex", "m_ProgFragment" })
        {
            if (!passElement.TryGetProperty(progKey, out var prog))
                continue;

            foreach (var sp in UnityShaderBlobParser.GetSubPrograms(prog))
            {
                var kws = ResolveSubProgramKeywords(sp.Element, keywordLookup);
                for (var i = 0; i < kws.Count; i++)
                {
                    for (var j = i + 1; j < kws.Count; j++)
                        pairs.Add((kws[i], kws[j]));
                }
            }
        }

        return pairs
            .OrderBy(p => p.First, StringComparer.Ordinal)
            .ThenBy(p => p.Second, StringComparer.Ordinal)
            .Select(p => new[] { p.First, p.Second })
            .ToList();
    }

    public static List<(string Tag, ShaderSubProgramRef SubProgram)> PickVariants(
        IReadOnlyList<ShaderSubProgramRef> subPrograms,
        Dictionary<int, string> invNameIndices,
        int passIndex)
    {
        var picked = new List<(string Tag, ShaderSubProgramRef SubProgram)>();
        if (subPrograms.Count == 0)
            return picked;

        var seenBlobs = new HashSet<int>();

        void AddIfNew(string tag, ShaderSubProgramRef sp)
        {
            var blobIndex = sp.Element.GetProperty("m_BlobIndex").GetInt32();
            if (seenBlobs.Add(blobIndex))
                picked.Add((tag, sp));
        }

        // 1. Base variant + every custom feature keyword combination (minimal total keywords).
        var byFeature = new Dictionary<string, (string[] Feats, int TotalCount, ShaderSubProgramRef SubProgram)>(
            StringComparer.Ordinal);

        foreach (var sp in subPrograms)
        {
            var kws = ResolveSubProgramKeywords(sp.Element, invNameIndices);
            var feats = kws.Where(k => !StandardKeywords.Contains(k)).ToArray();
            var key = string.Join('\0', feats);
            if (!byFeature.TryGetValue(key, out var prev) || kws.Count < prev.TotalCount)
                byFeature[key] = (feats, kws.Count, sp);
        }

        foreach (var (_, entry) in byFeature
                     .OrderBy(kv => kv.Value.Feats.Length)
                     .ThenBy(kv => kv.Key, StringComparer.Ordinal))
        {
            var tag = entry.Feats.Length == 0 ? "base" : "feat_" + string.Join("__", entry.Feats);
            AddIfNew(tag, entry.SubProgram);
        }

        // 2. On Pass 0, extract isolated minimal variants for key RP branches.
        if (passIndex == 0)
        {
            foreach (var targetKw in Pass0KeyBranches)
            {
                (int Penalty, ShaderSubProgramRef SubProgram)? best = null;
                foreach (var sp in subPrograms)
                {
                    var kws = ResolveSubProgramKeywords(sp.Element, invNameIndices);
                    if (!kws.Contains(targetKw))
                        continue;

                    var penalty = (kws.Contains("INSTANCING_ON") ? 10 : 0) +
                                  (kws.Contains("DOTS_INSTANCING_ON") ? 5 : 0) +
                                  kws.Count;
                    if (best is null || penalty < best.Value.Penalty)
                        best = (penalty, sp);
                }

                if (best is not null)
                    AddIfNew($"kw_{targetKw}", best.Value.SubProgram);
            }
        }

        return picked;
    }

    private static List<string> ResolveSubProgramKeywords(
        JsonElement subProgram,
        Dictionary<int, string> invNameIndices)
    {
        var set = new SortedSet<string>(StringComparer.Ordinal);
        foreach (var field in new[] { "m_GlobalKeywordIndices", "m_LocalKeywordIndices", "m_KeywordIndices" })
        {
            if (!subProgram.TryGetProperty(field, out var arr) || arr.ValueKind != JsonValueKind.Array)
                continue;

            foreach (var item in arr.EnumerateArray())
            {
                var idx = item.GetInt32();
                set.Add(invNameIndices.TryGetValue(idx, out var name) ? name : $"kw_{idx}");
            }
        }

        return set.ToList();
    }
}
