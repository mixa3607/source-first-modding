using System;
using System.IO;
using System.Linq;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.SceneManagement;

[InitializeOnLoad]
public static class SfmPlayModeSmokeRunner
{
    private const string ActiveKey = "SfmPlayModeSmokeActive";

    public static event Action CustomSubsystemChecks;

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
            BeginInPlayMode();
    }

    public static void Start()
    {
        var firstScene = EditorBuildSettings.scenes.FirstOrDefault(s => s.enabled);
        if (firstScene == null)
        {
            Debug.LogError("[SfmSmoke] No enabled scenes in EditorBuildSettings.");
            if (SfmBuildTools.IsBatchMode)
                EditorApplication.Exit(1);
            return;
        }

        EditorSceneManager.OpenScene(firstScene.path, OpenSceneMode.Single);

        SessionState.SetBool(ActiveKey, true);
        Debug.Log("[SfmSmoke] Entering PlayMode for automated runtime smoke test...");
#if UNITY_2019_1_OR_NEWER
        EditorApplication.EnterPlaymode();
#else
        EditorApplication.isPlaying = true;
#endif
    }

    private static void OnPlayModeStateChanged(PlayModeStateChange state)
    {
        if (!SessionState.GetBool(ActiveKey, false))
            return;

        if (state == PlayModeStateChange.EnteredPlayMode)
            BeginInPlayMode();
        else if (state == PlayModeStateChange.EnteredEditMode && _hooked)
            CleanupAndExit();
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

        if (_sceneNames.Length == 0)
        {
            _customFailures++;
            Debug.Log("[SfmSmoke] ERROR: No enabled scenes in EditorBuildSettings.");
            FinishPlayMode();
        }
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
        // Add or subscribe game-specific runtime checks (save/load roundtrip, localization, prefab instantiation, etc.).
        CustomSubsystemChecks?.Invoke();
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

        if (_sceneNames == null || _sceneIndex >= _sceneNames.Length)
        {
            FinishPlayMode();
            return;
        }

        Debug.Log($"[SfmSmoke] Scene [{_sceneIndex + 1}/{_sceneNames.Length}] '{_sceneNames[_sceneIndex]}': frames={_framesInScene}, exceptions={_sceneExceptions}, errors={_sceneErrors}");

        _sceneIndex++;
        _framesInScene = 0;
        _sceneExceptions = 0;
        _sceneErrors = 0;

        if (_sceneIndex >= _sceneNames.Length)
        {
            FinishPlayMode();
            return;
        }

        try
        {
            SceneManager.LoadScene(_sceneIndex, LoadSceneMode.Single);
        }
        catch (Exception ex)
        {
            _sceneExceptions++;
            _totalExceptions++;
            _customFailures++;
            Debug.Log($"[SfmSmoke] LoadScene(buildIndex={_sceneIndex}, '{_sceneNames[_sceneIndex]}') threw: {ex.GetType().Name}: {ex.Message}");
        }
    }

    private static void FinishPlayMode()
    {
        var count = _sceneNames?.Length ?? 0;
        Debug.Log($"[SfmSmoke] SUMMARY: scenes={count}, customFailures={_customFailures}, totalExceptions={_totalExceptions}, totalErrors={_totalErrors}");
        EditorApplication.update -= OnUpdate;
        Application.logMessageReceived -= OnLogMessage;
#if UNITY_2019_1_OR_NEWER
        EditorApplication.ExitPlaymode();
#else
        EditorApplication.isPlaying = false;
#endif
    }

    private static void CleanupAndExit()
    {
        SessionState.SetBool(ActiveKey, false);
        EditorApplication.update -= OnUpdate;
        Application.logMessageReceived -= OnLogMessage;
        _hooked = false;
        var failed = _customFailures > 0 || _totalExceptions > 0 || _totalErrors > 0;
        if (SfmBuildTools.IsBatchMode)
            EditorApplication.Exit(failed ? 1 : 0);
    }
}
