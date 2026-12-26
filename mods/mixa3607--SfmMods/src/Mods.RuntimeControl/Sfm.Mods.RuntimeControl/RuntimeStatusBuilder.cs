using System.Diagnostics;
using System.Text.Json.Nodes;
using BepInEx;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace Sfm.Mods.RuntimeControl;

internal static class RuntimeStatusBuilder
{
    private static Scene? _cachedDontDestroyScene;

    public static JsonObject BuildStatus(GameObject hostObject, RuntimeLogBuffer logBuffer, bool includeUnloadedScenes)
    {
        var activeScene = SceneManager.GetActiveScene();
        var ddolScene = ResolveDontDestroyOnLoadScene(hostObject);
        var (errors, warnings, buffered) = logBuffer.GetCounts();
        var dt = Time.unscaledDeltaTime;
        var fps = dt > 0.00001f ? Math.Round(1.0 / dt, 1) : 0.0;

        var stashKeys = new JsonArray();
        foreach (var key in RuntimeStash.Keys)
            stashKeys.Add(key);

        return new JsonObject
        {
            ["gameName"] = Application.productName,
            ["unityVersion"] = Application.unityVersion,
#if SFM_MONO
            ["backend"] = "mono",
#else
            ["backend"] = "il2cpp",
#endif
            ["processId"] = Process.GetCurrentProcess().Id,
            ["gameRootPath"] = Paths.GameRootPath,
            ["activeScene"] = new JsonObject
            {
                ["name"] = activeScene.name,
                ["path"] = activeScene.path,
                ["buildIndex"] = activeScene.buildIndex,
            },
            ["scenes"] = BuildScenesArray(activeScene, ddolScene, includeUnloadedScenes),
            ["frameCount"] = Time.frameCount,
            ["realtimeSinceStartup"] = Math.Round(Time.realtimeSinceStartup, 3),
            ["timeScale"] = Math.Round(Time.timeScale, 4),
            ["fps"] = fps,
            ["screen"] = new JsonObject
            {
                ["width"] = Screen.width,
                ["height"] = Screen.height,
                ["fullScreen"] = Screen.fullScreen,
            },
            ["runInBackground"] = Application.runInBackground,
            ["logs"] = new JsonObject
            {
                ["errors"] = errors,
                ["warnings"] = warnings,
                ["buffered"] = buffered,
            },
            ["stashKeys"] = stashKeys,
        };
    }

    private static JsonArray BuildScenesArray(Scene activeScene, Scene ddolScene, bool includeUnloaded)
    {
        var scenesArray = new JsonArray();
        var seenPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        for (var i = 0; i < SceneManager.sceneCount; i++)
        {
            var scene = SceneManager.GetSceneAt(i);
            if (!string.IsNullOrEmpty(scene.path))
                seenPaths.Add(scene.path);
            scenesArray.Add(DescribeLoadedScene(scene, activeScene, isDontDestroyOnLoad: false));
        }

        if (ddolScene.IsValid() && !string.IsNullOrEmpty(ddolScene.name))
            scenesArray.Add(DescribeLoadedScene(ddolScene, activeScene, isDontDestroyOnLoad: true));

        if (includeUnloaded)
        {
            var totalInBuild = SceneManager.sceneCountInBuildSettings;
            for (var i = 0; i < totalInBuild; i++)
            {
                var path = SceneUtility.GetScenePathByBuildIndex(i);
                if (string.IsNullOrEmpty(path) || !seenPaths.Add(path))
                    continue;

                scenesArray.Add(new JsonObject
                {
                    ["name"] = Path.GetFileNameWithoutExtension(path),
                    ["path"] = path,
                    ["buildIndex"] = i,
                    ["isLoaded"] = false,
                    ["isActive"] = false,
                    ["isDontDestroyOnLoad"] = false,
                    ["rootCount"] = null,
                });
            }
        }

        return scenesArray;
    }

    private static Scene ResolveDontDestroyOnLoadScene(GameObject? hostObject)
    {
        if (hostObject != null && hostObject.scene.IsValid() &&
            string.Equals(hostObject.scene.name, "DontDestroyOnLoad", StringComparison.Ordinal))
        {
            return hostObject.scene;
        }

        if (_cachedDontDestroyScene is { } cached && cached.IsValid() && !string.IsNullOrEmpty(cached.name))
            return cached;

        var probe = new GameObject("SfmRuntimeControlDdolProbe");
        UnityEngine.Object.DontDestroyOnLoad(probe);
        var scene = probe.scene;
        UnityEngine.Object.Destroy(probe);
        _cachedDontDestroyScene = scene;
        return scene;
    }

    private static JsonObject DescribeLoadedScene(Scene scene, Scene activeScene, bool isDontDestroyOnLoad)
    {
        int? rootCount = null;
        if (scene.isLoaded && scene.IsValid())
        {
            try
            {
                rootCount = scene.rootCount;
            }
            catch (Exception ex)
            {
                RuntimeStash.LoggerSource?.LogWarning($"Failed to read rootCount for scene '{scene.name}': {ex}");
            }
        }

        return new JsonObject
        {
            ["name"] = scene.name,
            ["path"] = scene.path,
            ["buildIndex"] = scene.buildIndex,
            ["isLoaded"] = scene.isLoaded,
            ["isActive"] = !isDontDestroyOnLoad && scene == activeScene,
            ["isDontDestroyOnLoad"] = isDontDestroyOnLoad,
            ["rootCount"] = rootCount,
        };
    }
}
