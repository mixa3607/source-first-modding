using System.Text.Json;

namespace Sfm.Tools.Services.Unity.Shaders;

internal readonly record struct ResolvedShaderSubProgram(
    ShaderSubProgramRef SubProgram,
    List<string> Keywords);

internal static class UnityShaderVariantSelector
{
    private static readonly HashSet<string> StandardKeywords = new(StringComparer.Ordinal)
    {
        // Fog
        "FOG_LINEAR", "FOG_EXP", "FOG_EXP2",
        // Instancing & stereo
        "INSTANCING_ON", "DOTS_INSTANCING_ON", "PROCEDURAL_INSTANCING_ON",
        "STEREO_INSTANCING_ON", "UNITY_SINGLE_PASS_STEREO",
        "STEREO_MULTIVIEW_ON", "STEREO_CUBEMAP_RENDER_ON",
        // Lightmaps, probes & tier/BRDF engine keywords
        "LIGHTMAP_ON", "DIRLIGHTMAP_COMBINED", "LIGHTMAP_SHADOW_MIXING",
        "DYNAMICLIGHTMAP_ON", "LIGHTPROBE_SH", "SHADOWS_SHADOWMASK",
        "UNITY_HDR_ON", "UNITY_SPECCUBE_BOX_PROJECTION", "UNITY_SPECCUBE_BLENDING",
        "UNITY_ENABLE_REFLECTION_BUFFERS", "UNITY_USE_DITHER_MASK_FOR_ALPHABLENDED_SHADOWS",
        "UNITY_PBS_USE_BRDF1", "UNITY_PBS_USE_BRDF2", "UNITY_PBS_USE_BRDF3",
        "UNITY_NO_FULL_STANDARD_SHADER", "UNITY_LIGHT_PROBE_PROXY_VOLUME",
        "EDITOR_VISUALIZATION", "META_PASS",
        // Built-in RP lighting & shadows
        "DIRECTIONAL", "DIRECTIONAL_COOKIE", "POINT", "POINT_COOKIE", "SPOT",
        "SHADOWS_SCREEN", "SHADOWS_DEPTH", "SHADOWS_CUBE", "SHADOWS_SOFT",
        "SHADOWS_NATIVE", "SHADOWS_SPLIT_SPHERES", "SHADOWS_SINGLE_CASCADE",
        "VERTEXLIGHT_ON", "POINT_LIGHT_COOKIES",
        // URP lighting & shadows
        "_MAIN_LIGHT_SHADOWS", "_MAIN_LIGHT_SHADOWS_CASCADE", "_MAIN_LIGHT_SHADOWS_SCREEN",
        "_ADDITIONAL_LIGHTS", "_ADDITIONAL_LIGHTS_VERTEX", "_ADDITIONAL_LIGHT_SHADOWS",
        "_SHADOWS_SOFT", "_SAMPLE_GI", "_SCREEN_SPACE_OCCLUSION",
        "_MIXED_LIGHTING_SUBTRACTIVE", "_CASTING_PUNCTUAL_LIGHT_SHADOW",
        "_FORWARD_PLUS", "_CLUSTER_LIGHT_LOOP", "_LIGHT_LAYERS", "_LIGHT_COOKIES",
        "DEBUG_DISPLAY", "_DBUFFER_MRT1", "_DBUFFER_MRT2", "_DBUFFER_MRT3",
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

    private static readonly string[] KeywordIndexFields =
    [
        "m_GlobalKeywordIndices",
        "m_LocalKeywordIndices",
        "m_KeywordIndices",
    ];

    public static bool IsStandardKeyword(string keyword) => StandardKeywords.Contains(keyword);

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

    public static List<ResolvedShaderSubProgram> ResolveKeywords(
        IReadOnlyList<ShaderSubProgramRef> subPrograms,
        Dictionary<int, string> keywordLookup)
    {
        var result = new List<ResolvedShaderSubProgram>(subPrograms.Count);
        foreach (var sp in subPrograms)
            result.Add(new ResolvedShaderSubProgram(sp, ResolveSubProgramKeywords(sp.Element, keywordLookup)));
        return result;
    }

    public static List<string[]> AnalyzeCoOccurringKeywords(
        IReadOnlyList<IReadOnlyList<ResolvedShaderSubProgram>> stageSubPrograms)
    {
        var pairs = new HashSet<(string First, string Second)>();

        foreach (var subPrograms in stageSubPrograms)
        {
            foreach (var item in subPrograms)
            {
                var kws = item.Keywords;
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
        IReadOnlyList<ResolvedShaderSubProgram> subPrograms,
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

        foreach (var (sp, kws) in subPrograms)
        {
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
                foreach (var (sp, kws) in subPrograms)
                {
                    if (!kws.Contains(targetKw))
                        continue;

                    var penalty = (kws.Contains("INSTANCING_ON") ? 10 : 0) +
                                  (kws.Contains("DOTS_INSTANCING_ON") ? 5 : 0) +
                                  (kws.Contains("STEREO_INSTANCING_ON") ? 10 : 0) +
                                  kws.Count;
                    if (best is null || penalty < best.Value.Penalty)
                        best = (penalty, sp);
                }

                if (best is not null)
                    AddIfNew($"kw_{targetKw}", best.Value.SubProgram);
            }
        }

        // 3. On any pass with STEREO_INSTANCING_ON, pick a minimal stereo variant (plus SOFTPARTICLES_ON + stereo if present).
        {
            (int Penalty, ShaderSubProgramRef SubProgram)? bestStereo = null;
            (int Penalty, ShaderSubProgramRef SubProgram)? bestSoftStereo = null;
            foreach (var (sp, kws) in subPrograms)
            {
                if (!kws.Contains("STEREO_INSTANCING_ON"))
                    continue;

                var penalty = (kws.Contains("INSTANCING_ON") ? 10 : 0) +
                              (kws.Contains("DOTS_INSTANCING_ON") ? 5 : 0) +
                              kws.Count;
                if (kws.Contains("SOFTPARTICLES_ON"))
                {
                    if (bestSoftStereo is null || penalty < bestSoftStereo.Value.Penalty)
                        bestSoftStereo = (penalty, sp);
                }
                else
                {
                    if (bestStereo is null || penalty < bestStereo.Value.Penalty)
                        bestStereo = (penalty, sp);
                }
            }

            if (bestStereo is not null)
                AddIfNew("kw_STEREO_INSTANCING_ON", bestStereo.Value.SubProgram);
            if (bestSoftStereo is not null)
                AddIfNew("kw_SOFTPARTICLES_ON__STEREO_INSTANCING_ON", bestSoftStereo.Value.SubProgram);
        }

        return picked;
    }

    private static List<string> ResolveSubProgramKeywords(
        JsonElement subProgram,
        Dictionary<int, string> invNameIndices)
    {
        var set = new SortedSet<string>(StringComparer.Ordinal);
        foreach (var field in KeywordIndexFields)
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
