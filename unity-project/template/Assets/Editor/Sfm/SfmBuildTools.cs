using System;
using System.IO;
using System.Linq;
using UnityEditor;
using UnityEditor.Build;
using UnityEditor.Build.Reporting;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.SceneManagement;

public sealed class SfmReflectionProbeSceneFix : IProcessSceneWithReport
{
    public int callbackOrder => 0;

    public void OnProcessScene(Scene scene, BuildReport report)
    {
        int converted = 0;
        foreach (var root in scene.GetRootGameObjects())
        {
            foreach (var probe in root.GetComponentsInChildren<ReflectionProbe>(true))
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
    public static Func<bool> BuildAddressablesHandler;
    public static Action FixDynamicFontsHandler;

    [MenuItem("SFM/Verify Shaders")]
    public static void VerifyShaders() => SfmProjectAudit.VerifyShaders();

    [MenuItem("SFM/Audit Project")]
    public static void AuditProject() => SfmProjectAudit.AuditProject();

    [MenuItem("SFM/Clean Missing Scripts")]
    public static void CleanMissingScripts() => SfmProjectAudit.CleanMissingScripts();

    [MenuItem("SFM/Fix Dynamic TMP Fonts")]
    public static void FixDynamicFonts()
    {
        if (FixDynamicFontsHandler != null)
        {
            FixDynamicFontsHandler();
            return;
        }

        Debug.Log("[SfmFixDynamicFonts] TextMeshPro package is not installed; skipping.");
        if (Application.isBatchMode)
            EditorApplication.Exit(0);
    }

    [MenuItem("SFM/Build Windows64 (Mono)")]
    public static void BuildWindows64() =>
        BuildWindows64WithBackend(ScriptingImplementation.Mono2x, "StandaloneWindows64");

    [MenuItem("SFM/Build Windows64 (IL2CPP)")]
    public static void BuildWindows64Il2Cpp() =>
        BuildWindows64WithBackend(ScriptingImplementation.IL2CPP, "StandaloneWindows64-IL2CPP");

    [MenuItem("SFM/Run PlayMode Smoke Test")]
    public static void RunPlayModeSmokeTest() => SfmPlayModeSmokeRunner.Start();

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
        var outExe = Path.Combine(outDir, ResolveExecutableName());

        var prevBackend = PlayerSettings.GetScriptingBackend(BuildTargetGroup.Standalone);
        BuildReport report = null;
        var addressablesFailed = false;
        try
        {
            if (prevBackend != backend)
                PlayerSettings.SetScriptingBackend(BuildTargetGroup.Standalone, backend);

            if (!TryBuildAddressablesContent())
            {
                addressablesFailed = true;
            }
            else
            {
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
        }
        finally
        {
            if (PlayerSettings.GetScriptingBackend(BuildTargetGroup.Standalone) != prevBackend)
            {
                PlayerSettings.SetScriptingBackend(BuildTargetGroup.Standalone, prevBackend);
                AssetDatabase.SaveAssets();
            }
        }

        if (addressablesFailed)
        {
            if (Application.isBatchMode)
                EditorApplication.Exit(1);
            return;
        }

        var summary = report.summary;
        Debug.Log($"[SfmBuild] Result={summary.result}, Backend={backend}, Errors={summary.totalErrors}, Warnings={summary.totalWarnings}, Size={summary.totalSize}, Time={summary.totalTime}");

        if (Application.isBatchMode)
            EditorApplication.Exit(summary.result == BuildResult.Succeeded ? 0 : 1);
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
