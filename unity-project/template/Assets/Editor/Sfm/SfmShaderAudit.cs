using System;
using System.Collections.Generic;
using System.Reflection;
using UnityEditor;
using UnityEditor.Rendering;
using UnityEngine;
using UnityEngine.Rendering;

public static class SfmShaderAudit
{
#if UNITY_2020_1_OR_NEWER
    private enum PassKind
    {
        ForwardBase,
        ForwardAdd,
        Meta,
        ShadowCaster,
        Deferred,
        Other,
    }

    private static readonly ShaderType[] BuildShaderStages =
    {
        ShaderType.Vertex,
        ShaderType.Fragment,
        ShaderType.Geometry,
        ShaderType.Hull,
        ShaderType.Domain,
    };

    private static readonly string[] BuildProbeKeywords =
    {
        "INSTANCING_ON",
        "SOFTPARTICLES_ON",
        "LIGHTMAP_ON",
        "FOG_LINEAR",
        "DIRECTIONAL",
        "SHADOWS_SCREEN",
    };

    private static readonly string[] StereoOrthogonalKeywords =
    {
        "INSTANCING_ON",
        "SOFTPARTICLES_ON",
        "LIGHTMAP_ON",
    };

    private static readonly HashSet<string> ForwardLightingOnlyKeywords = new HashSet<string>(StringComparer.Ordinal)
    {
        "LIGHTMAP_ON",
        "DIRLIGHTMAP_COMBINED",
        "DYNAMICLIGHTMAP_ON",
        "DIRECTIONAL",
        "SHADOWS_SCREEN",
        "SHADOWS_SHADOWMASK",
        "LIGHTPROBE_SH",
        "VERTEXLIGHT_ON",
    };

    private static readonly MethodInfo GetShaderGlobalKeywordsMethod = typeof(ShaderUtil).GetMethod(
        "GetShaderGlobalKeywords",
        BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public,
        null,
        new[] { typeof(Shader) },
        null);

    private static readonly MethodInfo GetShaderLocalKeywordsMethod = typeof(ShaderUtil).GetMethod(
        "GetShaderLocalKeywords",
        BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public,
        null,
        new[] { typeof(Shader) },
        null);
#endif

#if !UNITY_2019_1_OR_NEWER
    private static readonly MethodInfo GetShaderErrorsMethod = typeof(ShaderUtil).GetMethod(
        "GetShaderErrors",
        BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public,
        null,
        new[] { typeof(Shader) },
        null);
#endif

    public static void VerifyShaders()
    {
        var buildTarget = SfmXrAudit.ResolveBuildTarget();
#if UNITY_2020_1_OR_NEWER
        var compilerPlatform = ResolveShaderCompilerPlatform(buildTarget);
        var platformLabel = compilerPlatform.ToString();
#else
        const string platformLabel = "legacy";
#endif
        var stereoInstancing = SfmXrAudit.IsStereoInstancingActive();

        int total = 0, errorShaders = 0, totalErrors = 0, totalWarnings = 0, variantsChecked = 0;

        foreach (var guid in AssetDatabase.FindAssets("t:Shader", new[] { "Assets" }))
        {
            var path = AssetDatabase.GUIDToAssetPath(guid);
            var shader = AssetDatabase.LoadAssetAtPath<Shader>(path);
            if (shader == null) continue;
            total++;

            int errs = CollectShaderImportErrors(shader, path, ref totalErrors, ref totalWarnings);

#if UNITY_2020_1_OR_NEWER
            if (errs == 0)
            {
                errs += VerifyShaderBuildVariants(
                    shader,
                    path,
                    buildTarget,
                    compilerPlatform,
                    stereoInstancing,
                    ref variantsChecked,
                    ref totalErrors,
                    ref totalWarnings);
            }
#endif

            if (errs > 0) errorShaders++;
        }

        Debug.Log($"[SfmVerifyShaders] Checked {total} shaders ({variantsChecked} build variant stage(s), target={buildTarget}, platform={platformLabel}, stereoInstancing={stereoInstancing}): errorShaders={errorShaders}, totalErrors={totalErrors}, totalWarnings={totalWarnings}");
        if (SfmBuildTools.IsBatchMode && errorShaders > 0)
            EditorApplication.Exit(1);
    }

    private static int CollectShaderImportErrors(Shader shader, string path, ref int totalErrors, ref int totalWarnings)
    {
        int errs = 0;
#if UNITY_2019_1_OR_NEWER
        foreach (var msg in ShaderUtil.GetShaderMessages(shader))
        {
            if (msg.severity == ShaderCompilerMessageSeverity.Error)
            {
                errs++;
                totalErrors++;
                Debug.LogError($"[SfmVerifyShaders] ERROR {path} ({shader.name}) line {msg.line}: {msg.message} ({msg.messageDetails})");
            }
            else
            {
                totalWarnings++;
            }
        }
#else
        if (GetShaderErrorsMethod != null)
        {
            Array items = null;
            try
            {
                items = GetShaderErrorsMethod.Invoke(null, new object[] { shader }) as Array;
            }
            catch (Exception ex)
            {
                errs++;
                totalErrors++;
                Debug.LogError($"[SfmVerifyShaders] ERROR {path} ({shader.name}): failed to inspect legacy shader errors: {ex.Message}");
                return errs;
            }

            if (items != null)
            {
                const BindingFlags fieldFlags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
                foreach (var item in items)
                {
                    if (item == null) continue;
                    var itemType = item.GetType();
                    var warningField = itemType.GetField("warning", fieldFlags);
                    bool isWarning = warningField != null && Convert.ToInt32(warningField.GetValue(item)) != 0;
                    if (isWarning)
                    {
                        totalWarnings++;
                        continue;
                    }

                    errs++;
                    totalErrors++;
                    var lineField = itemType.GetField("line", fieldFlags);
                    var msgField = itemType.GetField("message", fieldFlags);
                    var detailsField = itemType.GetField("messageDetails", fieldFlags);
                    var line = lineField != null ? lineField.GetValue(item) : 0;
                    var msg = msgField != null ? msgField.GetValue(item) : "";
                    var details = detailsField != null ? detailsField.GetValue(item) : "";
                    Debug.LogError($"[SfmVerifyShaders] ERROR {path} ({shader.name}) line {line}: {msg} ({details})");
                }
            }
        }
        else if (!shader.isSupported)
        {
            errs++;
            totalErrors++;
            Debug.LogError($"[SfmVerifyShaders] ERROR {path} ({shader.name}): shader is not supported");
        }
#endif
        return errs;
    }

#if UNITY_2020_1_OR_NEWER

    private static int VerifyShaderBuildVariants(
        Shader shader,
        string path,
        BuildTarget buildTarget,
        ShaderCompilerPlatform compilerPlatform,
        bool stereoInstancing,
        ref int variantsChecked,
        ref int totalErrors,
        ref int totalWarnings)
    {
        ShaderData shaderData;
        try
        {
            shaderData = ShaderUtil.GetShaderData(shader);
        }
        catch (Exception ex)
        {
            totalErrors++;
            Debug.LogError($"[SfmVerifyShaders] ERROR {path} ({shader.name}): failed to inspect ShaderData: {ex.Message}");
            return 1;
        }

        if (shaderData == null || shaderData.SubshaderCount <= 0)
            return 0;

        int subshaderIndex = shaderData.ActiveSubshaderIndex;
        if (subshaderIndex < 0 || subshaderIndex >= shaderData.SubshaderCount)
            subshaderIndex = 0;

        var subshader = shaderData.GetSubshader(subshaderIndex);
        if (subshader == null || subshader.PassCount <= 0)
            return 0;

        HashSet<string> shaderWideKeywords = null;
        int shaderErrors = 0;

        for (int p = 0; p < subshader.PassCount; p++)
        {
            var pass = subshader.GetPass(p);
            if (pass == null) continue;

            var stages = new List<ShaderType>(2);
            foreach (var stage in BuildShaderStages)
            {
                if (pass.HasShaderStage(stage))
                    stages.Add(stage);
            }
            if (stages.Count == 0) continue;

            var passName = pass.Name;
            var passLabel = string.IsNullOrEmpty(passName) ? p.ToString() : $"{p} ({passName})";
            var passKind = ClassifyPass(pass);

            var passKeywords = GetDeclaredPassKeywords(
                shader,
                subshaderIndex,
                p,
                passKind,
                ref shaderWideKeywords);

            bool includeStereo = (stereoInstancing && passKind != PassKind.Meta)
                || passKeywords.Contains("STEREO_INSTANCING_ON");
            var keywordSets = BuildVariantKeywordSets(passKeywords, passKind, includeStereo);
            var reportedMessages = new HashSet<string>(StringComparer.Ordinal);
            var reportedFallbackFailures = new HashSet<ShaderType>();

            foreach (var keywords in keywordSets)
            {
                var kwLabel = keywords.Length == 0 ? "<default>" : string.Join(" ", keywords);

                foreach (var stage in stages)
                {
                    variantsChecked++;
                    ShaderData.VariantCompileInfo info;
                    try
                    {
                        info = pass.CompileVariant(stage, keywords, compilerPlatform, buildTarget);
                    }
                    catch (Exception ex)
                    {
                        shaderErrors++;
                        totalErrors++;
                        Debug.LogError($"[SfmVerifyShaders] ERROR {path} ({shader.name}) pass {passLabel} [{kwLabel}] ({stage}): CompileVariant threw {ex.GetType().Name}: {ex.Message}");
                        continue;
                    }

                    int stageErrors = 0;
                    var messages = info.Messages;
                    if (messages != null)
                    {
                        foreach (var msg in messages)
                        {
                            if (msg.severity == ShaderCompilerMessageSeverity.Error)
                            {
                                stageErrors++;
                                var dedupKey = $"{stage}|{msg.line}|{msg.message}|{msg.messageDetails}";
                                if (reportedMessages.Add(dedupKey))
                                {
                                    shaderErrors++;
                                    totalErrors++;
                                    Debug.LogError($"[SfmVerifyShaders] ERROR {path} ({shader.name}) pass {passLabel} [{kwLabel}] ({stage}) line {msg.line}: {msg.message} ({msg.messageDetails})");
                                }
                            }
                            else
                            {
                                totalWarnings++;
                            }
                        }
                    }

                    if (!info.Success && stageErrors == 0 && reportedFallbackFailures.Add(stage))
                    {
                        shaderErrors++;
                        totalErrors++;
                        Debug.LogError($"[SfmVerifyShaders] ERROR {path} ({shader.name}) pass {passLabel} [{kwLabel}] ({stage}): variant compilation failed without compiler messages");
                    }
                }
            }
        }

        return shaderErrors;
    }

    private static PassKind ClassifyPass(ShaderData.Pass pass)
    {
        if (IsPassLightMode(pass, "ForwardBase", "FORWARDBASE", "FORWARD"))
            return PassKind.ForwardBase;
        if (IsPassLightMode(pass, "ForwardAdd", "FORWARDADD", "FORWARD_DELTA"))
            return PassKind.ForwardAdd;
        if (IsPassLightMode(pass, "Meta", "META"))
            return PassKind.Meta;
        if (IsPassLightMode(pass, "ShadowCaster", "SHADOWCASTER"))
            return PassKind.ShadowCaster;
        if (IsPassLightMode(pass, "Deferred", "DEFERRED"))
            return PassKind.Deferred;
        return PassKind.Other;
    }

    private static bool IsPassLightMode(ShaderData.Pass pass, string lightModeTag, params string[] fallbackPassNames)
    {
#if UNITY_2021_2_OR_NEWER
        var tag = pass.FindTagValue(new ShaderTagId("LightMode"));
        if (tag != ShaderTagId.none)
            return tag == new ShaderTagId(lightModeTag);
#endif
        var passName = pass.Name;
        if (string.IsNullOrEmpty(passName))
            return false;

        foreach (var fallback in fallbackPassNames)
        {
            if (string.Equals(passName, fallback, StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    private static HashSet<string> GetDeclaredPassKeywords(
        Shader shader,
        int subshaderIndex,
        int passIndex,
        PassKind passKind,
        ref HashSet<string> cachedShaderWideKeywords)
    {
        var result = new HashSet<string>(StringComparer.Ordinal);
#if UNITY_2021_2_OR_NEWER
        var passId = new PassIdentifier((uint)subshaderIndex, (uint)passIndex);
        var passKws = ShaderUtil.GetPassKeywords(shader, in passId);
        if (passKws != null)
        {
            foreach (var kw in passKws)
            {
                if (!string.IsNullOrEmpty(kw.name))
                    result.Add(kw.name);
            }
            return result;
        }
#endif
        if (cachedShaderWideKeywords == null)
        {
            cachedShaderWideKeywords = GetShaderWideKeywords(shader);
        }

        foreach (var kw in cachedShaderWideKeywords)
        {
            if (passKind == PassKind.ForwardBase)
            {
                result.Add(kw);
            }
            else if (passKind == PassKind.ForwardAdd)
            {
                if (!ForwardLightingOnlyKeywords.Contains(kw) || string.Equals(kw, "DIRECTIONAL", StringComparison.Ordinal))
                    result.Add(kw);
            }
            else if (!ForwardLightingOnlyKeywords.Contains(kw))
            {
                result.Add(kw);
            }
        }

        return result;
    }

    private static HashSet<string> GetShaderWideKeywords(Shader shader)
    {
        var keywords = new HashSet<string>(StringComparer.Ordinal);
        AddKeywordsFromReflection(GetShaderGlobalKeywordsMethod, shader, keywords);
        AddKeywordsFromReflection(GetShaderLocalKeywordsMethod, shader, keywords);
        return keywords;
    }

    private static void AddKeywordsFromReflection(MethodInfo method, Shader shader, HashSet<string> target)
    {
        if (method == null) return;
        try
        {
            var list = method.Invoke(null, new object[] { shader }) as string[];
            if (list != null)
            {
                foreach (var kw in list)
                {
                    if (!string.IsNullOrEmpty(kw))
                        target.Add(kw);
                }
            }
        }
        catch
        {
            // Ignore reflection failures on unsupported Unity versions.
        }
    }

    private static List<string[]> BuildVariantKeywordSets(
        HashSet<string> passKeywords,
        PassKind passKind,
        bool includeStereoInstancing)
    {
        var sets = new List<string[]>();
        var seen = new HashSet<string>(StringComparer.Ordinal);

        Action<string[]> addSet = kws =>
        {
            Array.Sort(kws, StringComparer.Ordinal);
            var key = string.Join(" ", kws);
            if (seen.Add(key))
                sets.Add(kws);
        };

        string forwardAddAnchor = null;
        if (passKind == PassKind.ForwardAdd)
        {
            if (passKeywords.Contains("DIRECTIONAL"))
                forwardAddAnchor = "DIRECTIONAL";
            else if (passKeywords.Contains("POINT"))
                forwardAddAnchor = "POINT";
            else if (passKeywords.Contains("SPOT"))
                forwardAddAnchor = "SPOT";
            else if (passKeywords.Contains("DIRECTIONAL_COOKIE"))
                forwardAddAnchor = "DIRECTIONAL_COOKIE";
            else if (passKeywords.Contains("POINT_COOKIE"))
                forwardAddAnchor = "POINT_COOKIE";
        }

        Action<string[]> addAnchoredSet = extraKws =>
        {
            if (forwardAddAnchor == null)
            {
                addSet(extraKws);
                return;
            }

            var combined = new List<string>(extraKws.Length + 1) { forwardAddAnchor };
            foreach (var kw in extraKws)
            {
                if (!string.Equals(kw, forwardAddAnchor, StringComparison.Ordinal))
                    combined.Add(kw);
            }
            addSet(combined.ToArray());
        };

        addAnchoredSet(Array.Empty<string>());

        bool hasDirectional = passKeywords.Contains("DIRECTIONAL");
        var matchedProbes = new List<string>();
        foreach (var kw in BuildProbeKeywords)
        {
            if (!passKeywords.Contains(kw))
                continue;

            if (string.Equals(kw, "SHADOWS_SCREEN", StringComparison.Ordinal))
            {
                if (hasDirectional && passKind != PassKind.ForwardAdd)
                    matchedProbes.Add(kw);
                continue;
            }

            if (forwardAddAnchor != null && string.Equals(kw, forwardAddAnchor, StringComparison.Ordinal))
                continue;

            matchedProbes.Add(kw);
            addAnchoredSet(new[] { kw });
        }

        if (passKind != PassKind.ForwardAdd && hasDirectional && passKeywords.Contains("SHADOWS_SCREEN"))
            addAnchoredSet(new[] { "DIRECTIONAL", "SHADOWS_SCREEN" });
        if (passKind != PassKind.ForwardAdd && hasDirectional && passKeywords.Contains("LIGHTMAP_ON"))
            addAnchoredSet(new[] { "DIRECTIONAL", "LIGHTMAP_ON" });

        if (includeStereoInstancing)
        {
            addAnchoredSet(new[] { "STEREO_INSTANCING_ON" });

            if (matchedProbes.Count >= 2)
            {
                var combined = new List<string>(matchedProbes.Count + 1) { "STEREO_INSTANCING_ON" };
                combined.AddRange(matchedProbes);
                addAnchoredSet(combined.ToArray());

                foreach (var kw in StereoOrthogonalKeywords)
                {
                    if (passKeywords.Contains(kw))
                        addAnchoredSet(new[] { "STEREO_INSTANCING_ON", kw });
                }
            }
            else if (matchedProbes.Count == 1)
            {
                addAnchoredSet(new[] { "STEREO_INSTANCING_ON", matchedProbes[0] });
            }
        }
        else if (matchedProbes.Count >= 2)
        {
            addAnchoredSet(matchedProbes.ToArray());
        }

        return sets;
    }

    private static ShaderCompilerPlatform ResolveShaderCompilerPlatform(BuildTarget buildTarget)
    {
        try
        {
            var apis = PlayerSettings.GetGraphicsAPIs(buildTarget);
            if (apis != null)
            {
                foreach (var api in apis)
                {
                    switch (api)
                    {
                        case GraphicsDeviceType.Direct3D11:
                        case GraphicsDeviceType.Direct3D12:
                            return ShaderCompilerPlatform.D3D;
                        case GraphicsDeviceType.Vulkan:
                            return ShaderCompilerPlatform.Vulkan;
                        case GraphicsDeviceType.OpenGLCore:
                            return ShaderCompilerPlatform.OpenGLCore;
                        case GraphicsDeviceType.Metal:
                            return ShaderCompilerPlatform.Metal;
                        case GraphicsDeviceType.OpenGLES3:
                            return ShaderCompilerPlatform.GLES3x;
#if !UNITY_2023_1_OR_NEWER
                        case GraphicsDeviceType.OpenGLES2:
                            return ShaderCompilerPlatform.GLES20;
#endif
                    }
                }
            }
        }
        catch
        {
            // Fall through to D3D default.
        }

        return ShaderCompilerPlatform.D3D;
    }
#endif
}
