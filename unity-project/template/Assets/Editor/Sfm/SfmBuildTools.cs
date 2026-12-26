using System;
using System.IO;
using System.Linq;
using UnityEditor;
#if UNITY_2018_1_OR_NEWER
using UnityEditor.Build.Reporting;
#endif
using UnityEngine;

public static class SfmBuildTools
{
    public static Func<bool> BuildAddressablesHandler;
    public static Action FixDynamicFontsHandler;

    public static bool IsBatchMode
    {
        get
        {
#if UNITY_2018_2_OR_NEWER
            return Application.isBatchMode;
#else
            return UnityEditorInternal.InternalEditorUtility.inBatchMode;
#endif
        }
    }

    [MenuItem("SFM/Verify Shaders")]
    public static void VerifyShaders() => SfmProjectAudit.VerifyShaders();

    [MenuItem("SFM/Audit Project")]
    public static void AuditProject() => SfmProjectAudit.AuditProject();

    [MenuItem("SFM/Clean Missing Scripts")]
    public static void CleanMissingScripts() => SfmProjectAudit.CleanMissingScripts();

    [MenuItem("SFM/Repair AudioMixers")]
    public static void RepairAudioMixers() => SfmProjectAudit.RepairAudioMixers();

    [MenuItem("SFM/Fix Dynamic TMP Fonts")]
    public static void FixDynamicFonts()
    {
        if (FixDynamicFontsHandler != null)
        {
            FixDynamicFontsHandler();
            return;
        }

        Debug.Log("[SfmFixDynamicFonts] TextMeshPro package is not installed; skipping.");
        if (IsBatchMode)
            EditorApplication.Exit(0);
    }

    [MenuItem("SFM/Build Windows64 (Mono)")]
    public static void BuildWindows64() =>
        BuildStandaloneWithBackend(BuildTarget.StandaloneWindows64, ScriptingImplementation.Mono2x, "StandaloneWindows64");

    [MenuItem("SFM/Build Windows64 (IL2CPP)")]
    public static void BuildWindows64Il2Cpp() =>
        BuildStandaloneWithBackend(BuildTarget.StandaloneWindows64, ScriptingImplementation.IL2CPP, "StandaloneWindows64-IL2CPP");

    [MenuItem("SFM/Build Windows32 (Mono)")]
    public static void BuildWindows32() =>
        BuildStandaloneWithBackend(BuildTarget.StandaloneWindows, ScriptingImplementation.Mono2x, "StandaloneWindows");

    [MenuItem("SFM/Build Windows32 (IL2CPP)")]
    public static void BuildWindows32Il2Cpp() =>
        BuildStandaloneWithBackend(BuildTarget.StandaloneWindows, ScriptingImplementation.IL2CPP, "StandaloneWindows-IL2CPP");

    [MenuItem("SFM/Run PlayMode Smoke Test")]
    public static void RunPlayModeSmokeTest() => SfmPlayModeSmokeRunner.Start();

    private static void BuildStandaloneWithBackend(BuildTarget target, ScriptingImplementation backend, string defaultSubDir)
    {
        var scenes = EditorBuildSettings.scenes
            .Where(s => s.enabled)
            .Select(s => s.path)
            .ToArray();

        if (scenes.Length == 0)
        {
            Debug.LogError("[SfmBuild] No enabled scenes in EditorBuildSettings.");
            if (IsBatchMode)
                EditorApplication.Exit(1);
            return;
        }

        var outDir = Environment.GetEnvironmentVariable("SFM_BUILD_DIR");
        if (string.IsNullOrWhiteSpace(outDir))
            outDir = Path.GetFullPath(Path.Combine("Builds", defaultSubDir));

        Directory.CreateDirectory(outDir);
        var outExe = Path.Combine(outDir, ResolveExecutableName());

        var prevBackend = GetStandaloneScriptingBackend();
#if UNITY_2018_1_OR_NEWER
        BuildReport report = null;
#else
        string legacyError = null;
#endif
        var addressablesFailed = false;
        try
        {
            if (prevBackend != backend)
                SetStandaloneScriptingBackend(backend);

            if (BuildAddressablesHandler != null && EditorUserBuildSettings.activeBuildTarget != target)
            {
                if (!EditorUserBuildSettings.SwitchActiveBuildTarget(BuildTargetGroup.Standalone, target))
                {
                    Debug.LogError($"[SfmBuild] Failed to switch active build target to {target} before Addressables build.");
                    addressablesFailed = true;
                }
            }

            if (!addressablesFailed && !TryBuildAddressablesContent())
            {
                addressablesFailed = true;
            }
            else if (!addressablesFailed)
            {
                var options = new BuildPlayerOptions
                {
                    scenes = scenes,
                    locationPathName = outExe,
                    target = target,
                    options = BuildOptions.CompressWithLz4HC,
                };

                Debug.Log($"[SfmBuild] Building {target} ({backend}, {scenes.Length} scenes, LZ4HC) -> {outExe}");
#if UNITY_2018_1_OR_NEWER
                report = BuildPipeline.BuildPlayer(options);
#else
                legacyError = BuildPipeline.BuildPlayer(options);
#endif
            }
        }
        finally
        {
            if (GetStandaloneScriptingBackend() != prevBackend)
            {
                SetStandaloneScriptingBackend(prevBackend);
                AssetDatabase.SaveAssets();
            }
        }

        if (addressablesFailed)
        {
            if (IsBatchMode)
                EditorApplication.Exit(1);
            return;
        }

#if UNITY_2018_1_OR_NEWER
        var summary = report.summary;
        Debug.Log($"[SfmBuild] Result={summary.result}, Backend={backend}, Errors={summary.totalErrors}, Warnings={summary.totalWarnings}, Size={summary.totalSize}, Time={summary.totalTime}");

        if (IsBatchMode)
            EditorApplication.Exit(summary.result == BuildResult.Succeeded ? 0 : 1);
#else
        var succeeded = string.IsNullOrEmpty(legacyError);
        Debug.Log($"[SfmBuild] Result={(succeeded ? "Succeeded" : "Failed")}, Backend={backend}{(succeeded ? "" : ", Error=" + legacyError)}");

        if (IsBatchMode)
            EditorApplication.Exit(succeeded ? 0 : 1);
#endif
    }

    private static ScriptingImplementation GetStandaloneScriptingBackend()
    {
#if UNITY_2021_2_OR_NEWER
        return PlayerSettings.GetScriptingBackend(UnityEditor.Build.NamedBuildTarget.Standalone);
#else
        return PlayerSettings.GetScriptingBackend(BuildTargetGroup.Standalone);
#endif
    }

    private static void SetStandaloneScriptingBackend(ScriptingImplementation backend)
    {
#if UNITY_2021_2_OR_NEWER
        PlayerSettings.SetScriptingBackend(UnityEditor.Build.NamedBuildTarget.Standalone, backend);
#else
        PlayerSettings.SetScriptingBackend(BuildTargetGroup.Standalone, backend);
#endif
    }

    private static bool TryBuildAddressablesContent() =>
        BuildAddressablesHandler == null || BuildAddressablesHandler();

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
}
