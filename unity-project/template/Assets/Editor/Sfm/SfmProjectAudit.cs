using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.Rendering;

public static class SfmProjectAudit
{
    public static void VerifyShaders()
    {
        int total = 0, errorShaders = 0, totalErrors = 0, totalWarnings = 0;

        foreach (var guid in AssetDatabase.FindAssets("t:Shader", new[] { "Assets" }))
        {
            var path = AssetDatabase.GUIDToAssetPath(guid);
            var shader = AssetDatabase.LoadAssetAtPath<Shader>(path);
            if (shader == null) continue;
            total++;

            int errs = 0;
            foreach (var msg in ShaderUtil.GetShaderMessages(shader))
            {
                if (msg.severity == UnityEditor.Rendering.ShaderCompilerMessageSeverity.Error)
                {
                    errs++;
                    totalErrors++;
                    Debug.LogError($"[SfmVerifyShaders] ERROR {path} ({shader.name}) line {msg.line}: {msg.message} ({msg.messageDetails})");
                }
                else totalWarnings++;
            }

            if (errs > 0) errorShaders++;
        }

        Debug.Log($"[SfmVerifyShaders] Checked {total} shaders: errorShaders={errorShaders}, totalErrors={totalErrors}, totalWarnings={totalWarnings}");
        if (Application.isBatchMode && errorShaders > 0)
            EditorApplication.Exit(1);
    }

    public static void AuditProject()
    {
        int hardErrors = AuditMaterials() + AuditAnimationClips() + AuditScenes();
        AuditShadowedResources();
        AuditRenderPipelineAssets();
        AuditInputSystemSettings();
        if (Application.isBatchMode)
            EditorApplication.Exit(hardErrors > 0 ? 1 : 0);
    }

    public static void CleanMissingScripts()
    {
        int removedFromScenes = 0;
        foreach (var scenePath in CollectProjectScenes())
        {
            var scene = EditorSceneManager.OpenScene(scenePath, OpenSceneMode.Single);
            int removed = scene.GetRootGameObjects()
                .SelectMany(r => r.GetComponentsInChildren<Transform>(true))
                .Sum(tr => GameObjectUtility.RemoveMonoBehavioursWithMissingScript(tr.gameObject));
            if (removed == 0) continue;

            EditorSceneManager.MarkSceneDirty(scene);
            EditorSceneManager.SaveScene(scene);
            removedFromScenes += removed;
            Debug.Log($"[SfmClean] Scene '{scene.name}': removed {removed} missing script(s).");
        }

        int removedFromPrefabs = 0;
        foreach (var guid in AssetDatabase.FindAssets("t:Prefab", new[] { "Assets" }))
        {
            var path = AssetDatabase.GUIDToAssetPath(guid);
            var prefab = AssetDatabase.LoadAssetAtPath<GameObject>(path);
            if (prefab == null) continue;

            int count = prefab.GetComponentsInChildren<Transform>(true)
                .Sum(tr => GameObjectUtility.GetMonoBehavioursWithMissingScriptCount(tr.gameObject));
            if (count == 0) continue;

            using var scope = new PrefabUtility.EditPrefabContentsScope(path);
            int removed = scope.prefabContentsRoot.GetComponentsInChildren<Transform>(true)
                .Sum(tr => GameObjectUtility.RemoveMonoBehavioursWithMissingScript(tr.gameObject));
            if (removed > 0)
            {
                removedFromPrefabs += removed;
                Debug.Log($"[SfmClean] Prefab '{path}': removed {removed} missing script(s).");
            }
        }

        AssetDatabase.SaveAssets();
        Debug.Log($"[SfmClean] Done: scenesRemoved={removedFromScenes}, prefabsRemoved={removedFromPrefabs}");
        if (Application.isBatchMode)
            EditorApplication.Exit(0);
    }

    private static bool IsBrokenShader(Shader shader) =>
        shader == null || !shader.isSupported || shader.name == "Hidden/InternalErrorShader";

    private static string[] CollectProjectScenes()
    {
        var scenes = new HashSet<string>(StringComparer.Ordinal);
        foreach (var buildScene in EditorBuildSettings.scenes)
        {
            if (buildScene.enabled && !string.IsNullOrEmpty(buildScene.path))
                scenes.Add(buildScene.path);
        }

        if (AssetDatabase.IsValidFolder("Assets/Scenes"))
        {
            foreach (var guid in AssetDatabase.FindAssets("t:Scene", new[] { "Assets/Scenes" }))
            {
                var path = AssetDatabase.GUIDToAssetPath(guid);
                if (!string.IsNullOrEmpty(path))
                    scenes.Add(path);
            }
        }

        return scenes.OrderBy(p => p, StringComparer.Ordinal).ToArray();
    }

    private static int AuditMaterials()
    {
        int matCount = 0, badMats = 0;
        foreach (var guid in AssetDatabase.FindAssets("t:Material", new[] { "Assets" }))
        {
            var path = AssetDatabase.GUIDToAssetPath(guid);
            var mat = AssetDatabase.LoadAssetAtPath<Material>(path);
            if (mat == null) continue;
            matCount++;
            if (IsBrokenShader(mat.shader))
            {
                badMats++;
                Debug.LogError($"[SfmAudit] ERROR Material has broken/null shader: {path} ({(mat.shader == null ? "null" : mat.shader.name)})");
            }
        }

        Debug.Log($"[SfmAudit] Materials checked: {matCount}, brokenShaders={badMats}");
        return badMats;
    }

    private static int AuditAnimationClips()
    {
        int clipCount = 0, unresolved = 0;
        foreach (var guid in AssetDatabase.FindAssets("t:AnimationClip", new[] { "Assets" }))
        {
            var path = AssetDatabase.GUIDToAssetPath(guid);
            if (!path.EndsWith(".anim", StringComparison.OrdinalIgnoreCase)) continue;
            var clip = AssetDatabase.LoadAssetAtPath<AnimationClip>(path);
            if (clip == null) continue;
            clipCount++;
            foreach (var binding in AnimationUtility.GetCurveBindings(clip))
            {
                if (binding.propertyName != null && binding.propertyName.StartsWith("blendShape.path_0x", StringComparison.Ordinal))
                {
                    unresolved++;
                    Debug.LogError($"[SfmAudit] ERROR Unresolved blendShape curve in {path}: path='{binding.path}' prop='{binding.propertyName}'");
                }
            }
        }

        Debug.Log($"[SfmAudit] AnimationClips checked: {clipCount}, unresolvedBlendShapeBindings={unresolved}");
        return unresolved;
    }

    private static int AuditScenes()
    {
        var scenes = CollectProjectScenes();
        int hardErrors = 0, totalMissing = 0, totalBadRenderers = 0, totalUnbakedProbes = 0;

        foreach (var scenePath in scenes)
        {
            var scene = EditorSceneManager.OpenScene(scenePath, OpenSceneMode.Single);
            int sceneMissing = 0, sceneBadRenderers = 0, sceneUnbakedProbes = 0;

            foreach (var root in scene.GetRootGameObjects())
            {
                sceneMissing += root.GetComponentsInChildren<Transform>(true)
                    .Sum(tr => GameObjectUtility.GetMonoBehavioursWithMissingScriptCount(tr.gameObject));

                foreach (var r in root.GetComponentsInChildren<Renderer>(true))
                {
                    foreach (var m in r.sharedMaterials ?? Array.Empty<Material>())
                    {
                        if (m != null && IsBrokenShader(m.shader))
                        {
                            sceneBadRenderers++;
                            hardErrors++;
                            Debug.LogError($"[SfmAudit] ERROR Scene '{scene.name}' Renderer '{r.name}' has broken shader on material '{m.name}'");
                        }
                    }
                }

                sceneUnbakedProbes += root.GetComponentsInChildren<ReflectionProbe>(true)
                    .Count(p => p.mode == ReflectionProbeMode.Baked && p.bakedTexture == null);
            }

            totalMissing += sceneMissing;
            totalBadRenderers += sceneBadRenderers;
            totalUnbakedProbes += sceneUnbakedProbes;
            if (sceneMissing > 0)
            {
                hardErrors++;
                Debug.LogError($"[SfmAudit] ERROR Scene '{scene.name}' has {sceneMissing} missing script(s)");
            }

            Debug.Log($"[SfmAudit] Scene '{scene.name}': missingScripts={sceneMissing}, badRendererShaders={sceneBadRenderers}, unbakedProbes={sceneUnbakedProbes}");
        }

        Debug.Log($"[SfmAudit] Summary: scenes={scenes.Length}, missingScripts={totalMissing}, badRenderers={totalBadRenderers}, unbakedProbes={totalUnbakedProbes}, hardErrors={hardErrors}");
        return hardErrors;
    }

    private static void AuditShadowedResources()
    {
        var projectRoot = Path.GetFullPath(Path.Combine(Application.dataPath, ".."));
        var assetsDir = Path.Combine(projectRoot, "Assets");
        if (!Directory.Exists(assetsDir)) return;

        var assetResources = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        foreach (var (key, relPath) in EnumerateRuntimeResources(projectRoot, assetsDir, skipTestsDir: false))
        {
            if (!assetResources.TryGetValue(key, out var list))
            {
                list = new List<string>();
                assetResources[key] = list;
            }
            list.Add(relPath);
        }

        if (assetResources.Count == 0)
        {
            Debug.Log("[SfmAudit] Shadowed Resources checked: collisions=0");
            return;
        }

        int collisions = 0;
        foreach (var parent in new[] { Path.Combine(projectRoot, "Library", "PackageCache"), Path.Combine(projectRoot, "Packages") })
        {
            if (!Directory.Exists(parent)) continue;
            foreach (var pkgRoot in Directory.EnumerateDirectories(parent))
            {
                foreach (var (key, pkgRel) in EnumerateRuntimeResources(projectRoot, pkgRoot, skipTestsDir: true))
                {
                    if (!assetResources.TryGetValue(key, out var assetPaths)) continue;
                    foreach (var assetRel in assetPaths)
                    {
                        collisions++;
                        Debug.LogWarning($"[SfmAudit] WARN UPM package resource shadows Assets resource '{key}': package='{pkgRel}', asset='{assetRel}'");
                    }
                }
            }
        }

        Debug.Log($"[SfmAudit] Shadowed Resources checked: collisions={collisions}");
    }

    private static void AuditRenderPipelineAssets()
    {
        var byName = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        foreach (var guid in AssetDatabase.FindAssets("t:RenderPipelineAsset", new[] { "Assets" }))
        {
            var path = AssetDatabase.GUIDToAssetPath(guid);
            if (string.IsNullOrEmpty(path)) continue;
            var name = Path.GetFileNameWithoutExtension(path);
            if (!byName.TryGetValue(name, out var list))
            {
                list = new List<string>();
                byName[name] = list;
            }
            list.Add(path);
        }

#if UNITY_2019_3_OR_NEWER
        var activeRp = GraphicsSettings.defaultRenderPipeline;
#else
        var activeRp = GraphicsSettings.renderPipelineAsset;
#endif
        var activePath = activeRp != null ? AssetDatabase.GetAssetPath(activeRp) : "(none)";

        int duplicateGroups = 0;
        foreach (var kv in byName.OrderBy(k => k.Key, StringComparer.OrdinalIgnoreCase))
        {
            if (kv.Value.Count <= 1) continue;
            duplicateGroups++;
            kv.Value.Sort(StringComparer.Ordinal);
            Debug.LogWarning($"[SfmAudit] WARN Duplicate RenderPipelineAsset '{kv.Key}' ({kv.Value.Count} copies): {string.Join(", ", kv.Value)} (active in GraphicsSettings: '{activePath}')");
        }

        Debug.Log($"[SfmAudit] RenderPipelineAssets checked: uniqueNames={byName.Count}, duplicateGroups={duplicateGroups}, active='{activePath}'");
    }

    private static void AuditInputSystemSettings()
    {
        var inputAssets = AssetDatabase.FindAssets("t:InputSettings", new[] { "Assets" })
            .Select(AssetDatabase.GUIDToAssetPath)
            .Where(p => !string.IsNullOrEmpty(p))
            .Distinct(StringComparer.Ordinal)
            .OrderBy(p => p, StringComparer.Ordinal)
            .ToList();
        if (inputAssets.Count == 0) return;

        bool hasConfig = EditorBuildSettings.TryGetConfigObject("com.unity.input.settings", out UnityEngine.Object registered) && registered != null;
        var registeredPath = hasConfig ? AssetDatabase.GetAssetPath(registered) : "(none)";
        if (!hasConfig)
        {
            Debug.LogWarning($"[SfmAudit] WARN Found {inputAssets.Count} InputSettings asset(s) ({string.Join(", ", inputAssets)}) but EditorBuildSettings has no 'com.unity.input.settings' entry.");
        }
        else if (inputAssets.Count > 1)
        {
            Debug.LogWarning($"[SfmAudit] WARN Duplicate InputSettings assets ({inputAssets.Count} copies): {string.Join(", ", inputAssets)} (active in EditorBuildSettings: '{registeredPath}')");
        }

        Debug.Log($"[SfmAudit] InputSettings checked: assets={inputAssets.Count}, registered='{registeredPath}'");
    }

    private static IEnumerable<(string Key, string RelPath)> EnumerateRuntimeResources(string projectRoot, string scanRoot, bool skipTestsDir)
    {
        var pending = new Stack<string>();
        pending.Push(scanRoot);
        while (pending.Count > 0)
        {
            var dir = pending.Pop();
            foreach (var sub in Directory.EnumerateDirectories(dir))
            {
                var name = Path.GetFileName(sub);
                if (string.IsNullOrEmpty(name) || name.StartsWith(".") || name.EndsWith("~")
                    || string.Equals(name, "Editor", StringComparison.OrdinalIgnoreCase)
                    || (skipTestsDir && string.Equals(name, "Tests", StringComparison.OrdinalIgnoreCase)))
                {
                    continue;
                }

                if (string.Equals(name, "Resources", StringComparison.OrdinalIgnoreCase))
                {
                    foreach (var file in Directory.EnumerateFiles(sub, "*", SearchOption.AllDirectories))
                    {
                        var fileName = Path.GetFileName(file);
                        if (fileName.StartsWith(".")
                            || fileName.EndsWith(".meta", StringComparison.OrdinalIgnoreCase)
                            || fileName.EndsWith(".cs", StringComparison.OrdinalIgnoreCase)
                            || fileName.EndsWith(".asmdef", StringComparison.OrdinalIgnoreCase))
                        {
                            continue;
                        }

                        var relUnderRes = GetRelativeUnixPath(sub, file);
                        if (relUnderRes.Split('/').Any(seg => seg.StartsWith(".") || seg.EndsWith("~")))
                            continue;
                        var ext = Path.GetExtension(relUnderRes);
                        var key = string.IsNullOrEmpty(ext) ? relUnderRes : relUnderRes.Substring(0, relUnderRes.Length - ext.Length);
                        yield return (key, GetRelativeUnixPath(projectRoot, file));
                    }
                    continue;
                }

                pending.Push(sub);
            }
        }
    }

    private static string GetRelativeUnixPath(string root, string fullPath)
    {
        var prefix = root.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var rel = fullPath.Length > prefix.Length ? fullPath.Substring(prefix.Length + 1) : fullPath;
        return rel.Replace('\\', '/');
    }
}
