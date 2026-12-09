using System;
using System.IO;
using System.Linq;
using UnityEditor;
using UnityEditor.Build;
using UnityEditor.Build.Reporting;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.SceneManagement;

public sealed class SfmReflectionProbeSceneFix : IProcessSceneWithReport
{
    public int callbackOrder => 0;

    public void OnProcessScene(Scene scene, BuildReport report)
    {
        int converted = 0;
        var roots = scene.GetRootGameObjects();
        foreach (var root in roots)
        {
            var probes = root.GetComponentsInChildren<ReflectionProbe>(true);
            foreach (var probe in probes)
            {
                if (probe.mode == ReflectionProbeMode.Baked && probe.bakedTexture == null)
                {
                    probe.mode = ReflectionProbeMode.Realtime;
                    probe.refreshMode = ReflectionProbeRefreshMode.OnAwake;
                    probe.timeSlicingMode = ReflectionProbeTimeSlicingMode.NoTimeSlicing;
                    converted++;
                }
            }
        }

        if (converted > 0)
            Debug.Log($"[SfmSceneFix] Scene '{scene.name}': converted {converted} unbaked Baked ReflectionProbe(s) to Realtime OnAwake.");
    }
}

public static class SfmBuildTools
{
    [MenuItem("SFM/Verify Shaders")]
    public static void VerifyShaders()
    {
        var guids = AssetDatabase.FindAssets("t:Shader", new[] { "Assets" });

        int total = 0;
        int errorShaders = 0;
        int totalErrors = 0;
        int totalWarnings = 0;

        foreach (var guid in guids)
        {
            var path = AssetDatabase.GUIDToAssetPath(guid);
            var shader = AssetDatabase.LoadAssetAtPath<Shader>(path);
            if (shader == null) continue;
            total++;

            var messages = ShaderUtil.GetShaderMessages(shader);
            int errs = 0;
            foreach (var msg in messages)
            {
                if (msg.severity == UnityEditor.Rendering.ShaderCompilerMessageSeverity.Error)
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

            if (errs > 0) errorShaders++;
        }

        Debug.Log($"[SfmVerifyShaders] Checked {total} shaders: errorShaders={errorShaders}, totalErrors={totalErrors}, totalWarnings={totalWarnings}");
        if (Application.isBatchMode && errorShaders > 0)
            EditorApplication.Exit(1);
    }

    [MenuItem("SFM/Audit Project")]
    public static void AuditProject()
    {
        int hardErrors = 0;

        // 1. Audit all Materials for missing/error shaders
        int matCount = 0;
        int badMats = 0;
        foreach (var guid in AssetDatabase.FindAssets("t:Material", new[] { "Assets" }))
        {
            var path = AssetDatabase.GUIDToAssetPath(guid);
            var mat = AssetDatabase.LoadAssetAtPath<Material>(path);
            if (mat == null) continue;
            matCount++;
            if (mat.shader == null || mat.shader.name == "Hidden/InternalErrorShader")
            {
                badMats++;
                hardErrors++;
                Debug.LogError($"[SfmAudit] ERROR Material has broken/null shader: {path} ({(mat.shader == null ? "null" : mat.shader.name)})");
            }
        }
        Debug.Log($"[SfmAudit] Materials checked: {matCount}, brokenShaders={badMats}");

        // 2. Audit AnimationClips for unresolved blendShape.path_0x curves
        int clipCount = 0;
        int unresolvedBsClips = 0;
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
                    unresolvedBsClips++;
                    hardErrors++;
                    Debug.LogError($"[SfmAudit] ERROR Unresolved blendShape curve in {path}: path='{binding.path}' prop='{binding.propertyName}'");
                }
            }
        }
        Debug.Log($"[SfmAudit] AnimationClips checked: {clipCount}, unresolvedBlendShapeBindings={unresolvedBsClips}");

        // 3. Audit all enabled scenes in EditorBuildSettings
        var scenes = EditorBuildSettings.scenes.Where(s => s.enabled).Select(s => s.path).ToArray();
        int totalMissingScripts = 0;
        int totalBadRenderers = 0;
        int totalUnbakedProbes = 0;

        foreach (var scenePath in scenes)
        {
            var scene = EditorSceneManager.OpenScene(scenePath, OpenSceneMode.Single);
            int sceneMissing = 0;
            int sceneBadRenderers = 0;
            int sceneUnbakedProbes = 0;

            foreach (var root in scene.GetRootGameObjects())
            {
                foreach (var tr in root.GetComponentsInChildren<Transform>(true))
                {
                    sceneMissing += GameObjectUtility.GetMonoBehavioursWithMissingScriptCount(tr.gameObject);
                }

                foreach (var r in root.GetComponentsInChildren<Renderer>(true))
                {
                    var mats = r.sharedMaterials;
                    if (mats == null) continue;
                    foreach (var m in mats)
                    {
                        if (m != null && (m.shader == null || m.shader.name == "Hidden/InternalErrorShader"))
                        {
                            sceneBadRenderers++;
                            hardErrors++;
                            Debug.LogError($"[SfmAudit] ERROR Scene '{scene.name}' Renderer '{r.name}' has broken shader on material '{m.name}'");
                        }
                    }
                }

                foreach (var p in root.GetComponentsInChildren<ReflectionProbe>(true))
                {
                    if (p.mode == ReflectionProbeMode.Baked && p.bakedTexture == null)
                        sceneUnbakedProbes++;
                }
            }

            totalMissingScripts += sceneMissing;
            totalBadRenderers += sceneBadRenderers;
            totalUnbakedProbes += sceneUnbakedProbes;
            if (sceneMissing > 0)
            {
                hardErrors++;
                Debug.LogError($"[SfmAudit] ERROR Scene '{scene.name}' has {sceneMissing} missing script(s)");
            }
            Debug.Log($"[SfmAudit] Scene '{scene.name}': missingScripts={sceneMissing}, badRendererShaders={sceneBadRenderers}, unbakedProbes(autoFixedOnBuild)={sceneUnbakedProbes}");
        }

        Debug.Log($"[SfmAudit] Summary: scenes={scenes.Length}, missingScripts={totalMissingScripts}, badRenderers={totalBadRenderers}, unbakedProbes={totalUnbakedProbes}, hardErrors={hardErrors}");
        if (Application.isBatchMode)
            EditorApplication.Exit(hardErrors > 0 ? 1 : 0);
    }

    [MenuItem("SFM/Clean Missing Scripts")]
    public static void CleanMissingScripts()
    {
        int removedFromScenes = 0;
        var scenes = EditorBuildSettings.scenes.Where(s => s.enabled).Select(s => s.path).ToArray();
        foreach (var scenePath in scenes)
        {
            var scene = EditorSceneManager.OpenScene(scenePath, OpenSceneMode.Single);
            int removed = 0;
            foreach (var root in scene.GetRootGameObjects())
            {
                foreach (var tr in root.GetComponentsInChildren<Transform>(true))
                    removed += GameObjectUtility.RemoveMonoBehavioursWithMissingScript(tr.gameObject);
            }

            if (removed > 0)
            {
                EditorSceneManager.MarkSceneDirty(scene);
                EditorSceneManager.SaveScene(scene);
                removedFromScenes += removed;
                Debug.Log($"[SfmClean] Scene '{scene.name}': removed {removed} missing script(s).");
            }
        }

        int removedFromPrefabs = 0;
        foreach (var guid in AssetDatabase.FindAssets("t:Prefab", new[] { "Assets" }))
        {
            var path = AssetDatabase.GUIDToAssetPath(guid);
            var prefab = AssetDatabase.LoadAssetAtPath<GameObject>(path);
            if (prefab == null) continue;

            int count = 0;
            foreach (var tr in prefab.GetComponentsInChildren<Transform>(true))
                count += GameObjectUtility.GetMonoBehavioursWithMissingScriptCount(tr.gameObject);
            if (count == 0) continue;

            using var scope = new PrefabUtility.EditPrefabContentsScope(path);
            int removed = 0;
            foreach (var tr in scope.prefabContentsRoot.GetComponentsInChildren<Transform>(true))
                removed += GameObjectUtility.RemoveMonoBehavioursWithMissingScript(tr.gameObject);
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

    [MenuItem("SFM/Build Windows64 (Mono)")]
    public static void BuildWindows64()
    {
        BuildWindows64WithBackend(ScriptingImplementation.Mono2x, "StandaloneWindows64");
    }

    [MenuItem("SFM/Build Windows64 (IL2CPP)")]
    public static void BuildWindows64Il2Cpp()
    {
        BuildWindows64WithBackend(ScriptingImplementation.IL2CPP, "StandaloneWindows64-IL2CPP");
    }

    private static void BuildWindows64WithBackend(ScriptingImplementation backend, string defaultSubDir)
    {
        var scenes = EditorBuildSettings.scenes
            .Where(s => s.enabled)
            .Select(s => s.path)
            .ToArray();

        if (scenes.Length == 0)
        {
            Debug.LogError("[SfmBuild] No enabled scenes in EditorBuildSettings.");
            if (Application.isBatchMode)
                EditorApplication.Exit(1);
            return;
        }

        var outDir = Environment.GetEnvironmentVariable("SFM_BUILD_DIR");
        if (string.IsNullOrWhiteSpace(outDir))
            outDir = Path.GetFullPath(Path.Combine("Builds", defaultSubDir));

        Directory.CreateDirectory(outDir);
        var exeName = ResolveExecutableName();
        var outExe = Path.Combine(outDir, exeName);

        var prevBackend = PlayerSettings.GetScriptingBackend(BuildTargetGroup.Standalone);
        BuildReport report;
        try
        {
            if (prevBackend != backend)
                PlayerSettings.SetScriptingBackend(BuildTargetGroup.Standalone, backend);

            var options = new BuildPlayerOptions
            {
                scenes = scenes,
                locationPathName = outExe,
                target = BuildTarget.StandaloneWindows64,
                options = BuildOptions.CompressWithLz4HC,
            };

            Debug.Log($"[SfmBuild] Building StandaloneWindows64 ({backend}, {scenes.Length} scenes, LZ4HC) -> {outExe}");
            report = BuildPipeline.BuildPlayer(options);
        }
        finally
        {
            if (PlayerSettings.GetScriptingBackend(BuildTargetGroup.Standalone) != prevBackend)
            {
                PlayerSettings.SetScriptingBackend(BuildTargetGroup.Standalone, prevBackend);
                AssetDatabase.SaveAssets();
            }
        }

        var summary = report.summary;
        Debug.Log($"[SfmBuild] Result={summary.result}, Backend={backend}, Errors={summary.totalErrors}, Warnings={summary.totalWarnings}, Size={summary.totalSize}, Time={summary.totalTime}");

        if (Application.isBatchMode)
            EditorApplication.Exit(summary.result == BuildResult.Succeeded ? 0 : 1);
    }

    private static string ResolveExecutableName()
    {
        var raw = Environment.GetEnvironmentVariable("SFM_EXE_NAME");
        if (string.IsNullOrWhiteSpace(raw))
            raw = PlayerSettings.productName;
        if (string.IsNullOrWhiteSpace(raw))
            raw = "Game";

        foreach (var ch in Path.GetInvalidFileNameChars())
            raw = raw.Replace(ch, '_');

        raw = raw.Trim();
        return raw.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? raw : $"{raw}.exe";
    }

    [MenuItem("SFM/Run PlayMode Smoke Test")]
    public static void RunPlayModeSmokeTest()
    {
        SfmPlayModeSmokeRunner.Start();
    }
}

[InitializeOnLoad]
internal static class SfmPlayModeSmokeRunner
{
    private const string ActiveKey = "SfmPlayModeSmokeActive";

    private static string[] _sceneNames;
    private static int _sceneIndex = -1;
    private static int _framesInScene;
    private static int _sceneExceptions;
    private static int _sceneErrors;
    private static int _customFailures;
    private static int _totalExceptions;
    private static int _totalErrors;
    private static bool _customChecksRun;
    private static bool _hooked;

    static SfmPlayModeSmokeRunner()
    {
        EditorApplication.playModeStateChanged += OnPlayModeStateChanged;
        if (SessionState.GetBool(ActiveKey, false) && EditorApplication.isPlaying)
        {
            BeginInPlayMode();
        }
    }

    public static void Start()
    {
        var firstScene = EditorBuildSettings.scenes.FirstOrDefault(s => s.enabled);
        if (firstScene != null)
        {
            EditorSceneManager.OpenScene(firstScene.path, OpenSceneMode.Single);
        }

        SessionState.SetBool(ActiveKey, true);
        Debug.Log("[SfmSmoke] Entering PlayMode for automated runtime smoke test...");
        EditorApplication.EnterPlaymode();
    }

    private static void OnPlayModeStateChanged(PlayModeStateChange state)
    {
        if (!SessionState.GetBool(ActiveKey, false))
            return;

        if (state == PlayModeStateChange.EnteredPlayMode)
        {
            BeginInPlayMode();
        }
        else if (state == PlayModeStateChange.EnteredEditMode && _hooked)
        {
            CleanupAndExit();
        }
    }

    private static void BeginInPlayMode()
    {
        if (_hooked) return;
        _hooked = true;
        _sceneNames = EditorBuildSettings.scenes
            .Where(s => s.enabled)
            .Select(s => Path.GetFileNameWithoutExtension(s.path))
            .ToArray();
        _sceneIndex = 0;
        _framesInScene = 0;
        _sceneExceptions = 0;
        _sceneErrors = 0;
        _customFailures = 0;
        _totalExceptions = 0;
        _totalErrors = 0;
        _customChecksRun = false;

        Application.logMessageReceived += OnLogMessage;
        EditorApplication.update += OnUpdate;
        Debug.Log($"[SfmSmoke] PlayMode entered. Testing {_sceneNames.Length} enabled scene(s).");
    }

    private static void OnLogMessage(string condition, string stackTrace, LogType type)
    {
        if (condition != null && condition.StartsWith("[SfmSmoke]", StringComparison.Ordinal))
            return;

        var sceneName = CurrentSceneName();
        if (type == LogType.Exception)
        {
            _sceneExceptions++;
            _totalExceptions++;
            var firstLine = string.IsNullOrEmpty(stackTrace) ? "" : stackTrace.Split('\n')[0].Trim();
            Debug.Log($"[SfmSmoke] EXCEPTION in scene '{sceneName}': {condition} | {firstLine}");
        }
        else if (type == LogType.Error || type == LogType.Assert)
        {
            _sceneErrors++;
            _totalErrors++;
            Debug.Log($"[SfmSmoke] ERROR in scene '{sceneName}': {condition}");
        }
    }

    private static string CurrentSceneName()
    {
        if (_sceneNames == null || _sceneIndex < 0 || _sceneIndex >= _sceneNames.Length)
            return SceneManager.GetActiveScene().name;
        return _sceneNames[_sceneIndex];
    }

    private static void RunCustomSubsystemChecks()
    {
        // Add game-specific runtime checks here (save/load roundtrip, prefab instantiation, etc.).
    }

    private static void OnUpdate()
    {
        if (!EditorApplication.isPlaying)
            return;

        _framesInScene++;
        if (!_customChecksRun && _framesInScene >= 5)
        {
            _customChecksRun = true;
            try
            {
                RunCustomSubsystemChecks();
            }
            catch (Exception ex)
            {
                _customFailures++;
                Debug.Log($"[SfmSmoke] Custom subsystem check FAILED: {ex.GetType().Name}: {ex.Message}");
            }
        }

        if (_framesInScene < 12)
            return;

        Debug.Log($"[SfmSmoke] Scene [{_sceneIndex + 1}/{_sceneNames.Length}] '{_sceneNames[_sceneIndex]}': frames={_framesInScene}, exceptions={_sceneExceptions}, errors={_sceneErrors}");

        _sceneIndex++;
        _framesInScene = 0;
        _sceneExceptions = 0;
        _sceneErrors = 0;

        if (_sceneIndex >= _sceneNames.Length)
        {
            Debug.Log($"[SfmSmoke] SUMMARY: scenes={_sceneNames.Length}, customFailures={_customFailures}, totalExceptions={_totalExceptions}, totalErrors={_totalErrors}");
            EditorApplication.update -= OnUpdate;
            Application.logMessageReceived -= OnLogMessage;
            EditorApplication.ExitPlaymode();
            return;
        }

        try
        {
            SceneManager.LoadScene(_sceneNames[_sceneIndex], LoadSceneMode.Single);
        }
        catch (Exception ex)
        {
            _sceneExceptions++;
            _totalExceptions++;
            _customFailures++;
            Debug.Log($"[SfmSmoke] LoadScene('{_sceneNames[_sceneIndex]}') threw: {ex.GetType().Name}: {ex.Message}");
        }
    }

    private static void CleanupAndExit()
    {
        SessionState.SetBool(ActiveKey, false);
        EditorApplication.update -= OnUpdate;
        Application.logMessageReceived -= OnLogMessage;
        _hooked = false;
        var failed = _customFailures > 0 || _totalExceptions > 0 || _totalErrors > 0;
        if (Application.isBatchMode)
            EditorApplication.Exit(failed ? 1 : 0);
    }
}
