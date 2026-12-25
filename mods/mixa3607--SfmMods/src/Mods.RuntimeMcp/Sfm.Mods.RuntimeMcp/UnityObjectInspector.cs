using System.Diagnostics;
using System.Globalization;
using System.Reflection;
using System.Text.Json.Nodes;
using BepInEx;
using UnityEngine;
using UnityEngine.SceneManagement;
#if !SFM_MONO
using Il2CppInterop.Runtime;
#endif

namespace Sfm.Mods.RuntimeMcp;

internal static class UnityObjectInspector
{
    private static Scene? _cachedDontDestroyScene;

    public static JsonObject BuildStatus(GameObject hostObject, RuntimeLogBuffer logBuffer)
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
            ["loadedSceneCount"] = SceneManager.sceneCount,
            ["dontDestroyOnLoadScene"] = ddolScene.IsValid() ? ddolScene.name : null,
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

    public static JsonObject ListScenes(GameObject hostObject, bool includeUnloaded)
    {
        var activeScene = SceneManager.GetActiveScene();
        var scenesArray = new JsonArray();
        var seenPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        for (var i = 0; i < SceneManager.sceneCount; i++)
        {
            var scene = SceneManager.GetSceneAt(i);
            if (!string.IsNullOrEmpty(scene.path))
                seenPaths.Add(scene.path);
            scenesArray.Add(DescribeLoadedScene(scene, activeScene, isDontDestroyOnLoad: false));
        }

        var ddol = ResolveDontDestroyOnLoadScene(hostObject);
        if (ddol.IsValid() && !string.IsNullOrEmpty(ddol.name))
            scenesArray.Add(DescribeLoadedScene(ddol, activeScene, isDontDestroyOnLoad: true));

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

        return new JsonObject
        {
            ["scenes"] = scenesArray,
            ["count"] = scenesArray.Count,
        };
    }

    public static JsonObject SearchObjects(
        string? query,
        string? pathFilter,
        string? requestedType,
        string? sceneFilter,
        bool includeInactive,
        bool exact,
        int limit)
    {
        var clampedLimit = Math.Clamp(limit, 1, 500);
        var clrType = ResolveUnityObjectSearchType(requestedType);
        var objects = FindAllUnityObjects(clrType);

        var matches = new JsonArray();
        var totalMatched = 0;

        foreach (var raw in objects)
        {
            if (raw == null)
                continue;

            var objName = raw.name;
            if (!string.IsNullOrEmpty(query))
            {
                var comparison = StringComparison.OrdinalIgnoreCase;
                var nameMatch = exact
                    ? string.Equals(objName, query, comparison)
                    : objName.IndexOf(query, comparison) >= 0;
                if (!nameMatch)
                    continue;
            }

            var go = ExtractGameObject(raw);
            if (!includeInactive && go != null && !go.activeInHierarchy)
                continue;

            var sceneName = go != null && go.scene.IsValid() ? go.scene.name : null;
            if (!string.IsNullOrEmpty(sceneFilter) &&
                !string.Equals(sceneName, sceneFilter, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var hierarchyPath = go != null ? GetHierarchyPath(go.transform) : null;
            if (!string.IsNullOrEmpty(pathFilter) &&
                (hierarchyPath is null || hierarchyPath.IndexOf(pathFilter, StringComparison.OrdinalIgnoreCase) < 0))
            {
                continue;
            }

            totalMatched++;
            if (matches.Count >= clampedLimit)
                continue;

            matches.Add(new JsonObject
            {
                ["instanceId"] = raw.GetInstanceID(),
                ["name"] = objName,
                ["type"] = UnityValueSerializer.GetRuntimeTypeName(raw),
                ["hierarchyPath"] = hierarchyPath,
                ["scene"] = sceneName,
                ["activeSelf"] = go != null ? go.activeSelf : null,
                ["activeInHierarchy"] = go != null ? go.activeInHierarchy : null,
            });
        }

        return new JsonObject
        {
            ["matches"] = matches,
            ["returnedCount"] = matches.Count,
            ["totalMatched"] = totalMatched,
            ["truncated"] = totalMatched > matches.Count,
        };
    }

    public static JsonObject InspectObject(
        int? instanceId,
        string? hierarchyPath,
        string? stashKey,
        string? componentSelector,
        bool includeNonPublic,
        int maxChildren,
        int maxMembers)
    {
        var clampedChildren = Math.Clamp(maxChildren, 1, 500);
        var clampedMembers = Math.Clamp(maxMembers, 1, 500);

        var target = ResolveInspectTarget(instanceId, hierarchyPath, stashKey);
        target = UnityValueSerializer.RewrapToConcreteClrType(target);

        if (target is UnityEngine.Object uo && ExtractGameObject(uo) is { } go &&
            (target is GameObject || UnityValueSerializer.GetRuntimeTypeName(target) == "UnityEngine.GameObject"))
        {
            if (!string.IsNullOrWhiteSpace(componentSelector))
            {
                var selected = SelectComponent(go, componentSelector.Trim());
                return DescribeReflectedObject(UnityValueSerializer.RewrapToConcreteClrType(selected), includeNonPublic, clampedMembers);
            }

            return DescribeGameObject(go, clampedChildren);
        }

        return DescribeReflectedObject(target, includeNonPublic, clampedMembers);
    }

    private static Scene ResolveDontDestroyOnLoadScene(GameObject? hostObject)
    {
        if (hostObject != null && hostObject.scene.IsValid() && !string.IsNullOrEmpty(hostObject.scene.name))
            return hostObject.scene;

        if (_cachedDontDestroyScene is { } cached && cached.IsValid() && !string.IsNullOrEmpty(cached.name))
            return cached;

        var probe = new GameObject("SfmRuntimeMcpDdolProbe");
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
                rootCount = null;
            }
        }

        return new JsonObject
        {
            ["name"] = scene.name,
            ["path"] = scene.path,
            ["buildIndex"] = scene.buildIndex,
            ["isLoaded"] = scene.isLoaded,
            ["isActive"] = scene == activeScene,
            ["isDontDestroyOnLoad"] = isDontDestroyOnLoad,
            ["rootCount"] = rootCount,
        };
    }

    private static JsonObject DescribeGameObject(GameObject go, int maxChildren)
    {
        var tr = go.transform;
        var components = new JsonArray();
        foreach (var comp in go.GetComponents<Component>())
        {
            if (comp == null)
                continue;

            bool? enabled = TryAsBehaviour(comp) is { } behaviour ? behaviour.enabled : null;
            components.Add(new JsonObject
            {
                ["instanceId"] = comp.GetInstanceID(),
                ["type"] = UnityValueSerializer.GetRuntimeTypeName(comp),
                ["enabled"] = enabled,
            });
        }

        var children = new JsonArray();
        var totalChildren = tr.childCount;
        var count = Math.Min(totalChildren, maxChildren);
        for (var i = 0; i < count; i++)
        {
            var child = tr.GetChild(i);
            if (child == null)
                continue;

            var childGo = child.gameObject;
            children.Add(new JsonObject
            {
                ["instanceId"] = childGo.GetInstanceID(),
                ["name"] = childGo.name,
                ["activeSelf"] = childGo.activeSelf,
                ["childCount"] = child.childCount,
            });
        }

        return new JsonObject
        {
            ["instanceId"] = go.GetInstanceID(),
            ["name"] = go.name,
            ["type"] = "UnityEngine.GameObject",
            ["scene"] = go.scene.IsValid() ? go.scene.name : null,
            ["hierarchyPath"] = GetHierarchyPath(tr),
            ["activeSelf"] = go.activeSelf,
            ["activeInHierarchy"] = go.activeInHierarchy,
            ["tag"] = SafeRead(() => go.tag),
            ["layer"] = go.layer,
            ["transform"] = new JsonObject
            {
                ["position"] = UnityValueSerializer.FormatVector3(tr.position),
                ["localPosition"] = UnityValueSerializer.FormatVector3(tr.localPosition),
                ["localEulerAngles"] = UnityValueSerializer.FormatVector3(tr.localEulerAngles),
                ["localScale"] = UnityValueSerializer.FormatVector3(tr.localScale),
            },
            ["components"] = components,
            ["children"] = children,
            ["totalChildren"] = totalChildren,
            ["childrenTruncated"] = totalChildren > count,
        };
    }

    private static JsonObject DescribeReflectedObject(object target, bool includeNonPublic, int maxMembers)
    {
        var result = new JsonObject
        {
            ["type"] = UnityValueSerializer.GetRuntimeTypeName(target),
        };

        if (target is UnityEngine.Object uo)
        {
            result["instanceId"] = uo.GetInstanceID();
            result["name"] = uo.name;
            if (TryAsComponent(uo) is { } comp && comp.gameObject != null)
            {
                result["gameObjectId"] = comp.gameObject.GetInstanceID();
                result["hierarchyPath"] = GetHierarchyPath(comp.transform);
                result["scene"] = comp.gameObject.scene.IsValid() ? comp.gameObject.scene.name : null;
            }
        }

        var membersObj = UnityValueSerializer.SerializeObjectMembers(
            target,
            includeNonPublic,
            maxMembers,
            out var added,
            out var total);

        result["members"] = membersObj;
        result["memberCount"] = added;
        result["totalMembers"] = total;
        result["membersTruncated"] = total > added;
        return result;
    }

    private static object ResolveInspectTarget(int? instanceId, string? hierarchyPath, string? stashKey)
    {
        if (!string.IsNullOrWhiteSpace(stashKey))
        {
            if (!RuntimeStash.TryGet(stashKey.Trim(), out var stashed) || stashed is null)
                throw new InvalidOperationException($"No non-null object found in RuntimeStash for key '{stashKey}'.");
            return stashed;
        }

        if (instanceId.HasValue)
        {
            foreach (var obj in FindAllUnityObjects(typeof(UnityEngine.Object)))
            {
                if (obj != null && obj.GetInstanceID() == instanceId.Value)
                    return obj;
            }

            throw new InvalidOperationException($"Unity object with instanceId {instanceId.Value} was not found.");
        }

        if (!string.IsNullOrWhiteSpace(hierarchyPath))
        {
            var targetPath = hierarchyPath.Trim().Trim('/');
            foreach (var obj in FindAllUnityObjects(typeof(GameObject)))
            {
                var go = ExtractGameObject(obj);
                if (go != null && string.Equals(GetHierarchyPath(go.transform), targetPath, StringComparison.OrdinalIgnoreCase))
                    return go;
            }

            throw new InvalidOperationException($"GameObject at hierarchy path '{hierarchyPath}' was not found.");
        }

        throw new ArgumentException("Provide one of 'instance_id', 'hierarchy_path', or 'stash_key'.");
    }

    private static Component SelectComponent(GameObject go, string selector)
    {
        var components = go.GetComponents<Component>().Where(c => c != null).ToArray();
        if (int.TryParse(selector, NumberStyles.Integer, CultureInfo.InvariantCulture, out var index))
        {
            if (index < 0 || index >= components.Length)
                throw new ArgumentOutOfRangeException(nameof(selector), $"Component index {index} is out of range (0..{components.Length - 1}).");
            return components[index];
        }

        var match = components.FirstOrDefault(c =>
                        string.Equals(UnityValueSerializer.GetRuntimeTypeName(c), selector, StringComparison.OrdinalIgnoreCase) ||
                        string.Equals(GetShortName(UnityValueSerializer.GetRuntimeTypeName(c)), selector, StringComparison.OrdinalIgnoreCase))
                    ?? components.FirstOrDefault(c =>
                        UnityValueSerializer.GetRuntimeTypeName(c).IndexOf(selector, StringComparison.OrdinalIgnoreCase) >= 0);

        return match ?? throw new InvalidOperationException(
            $"Component matching '{selector}' was not found on GameObject '{go.name}'.");
    }

    private static Type ResolveUnityObjectSearchType(string? requestedType)
    {
        if (string.IsNullOrWhiteSpace(requestedType))
            return typeof(GameObject);

        var name = requestedType.Trim();
        var candidate = UnityValueSerializer.FindClrType(name)
                        ?? UnityValueSerializer.FindClrType($"UnityEngine.{name}")
                        ?? FindShortUnityObjectType(name);

        if (candidate is null || !typeof(UnityEngine.Object).IsAssignableFrom(candidate))
            throw new ArgumentException($"Type '{name}' was not found or does not derive from UnityEngine.Object.");

        return candidate;
    }

    private static UnityEngine.Object[] FindAllUnityObjects(Type clrType)
    {
#if SFM_MONO
        return Resources.FindObjectsOfTypeAll(clrType);
#else
        return Resources.FindObjectsOfTypeAll(Il2CppType.From(clrType));
#endif
    }

    private static Type? FindShortUnityObjectType(string shortName)
    {
        foreach (var asm in AppDomain.CurrentDomain.GetAssemblies())
        {
            Type?[] types;
            try
            {
                types = asm.GetTypes();
            }
            catch (ReflectionTypeLoadException ex)
            {
                types = ex.Types;
            }
            catch (Exception ex) when (ex is TypeLoadException or FileNotFoundException or FileLoadException or BadImageFormatException or NotSupportedException)
            {
                continue;
            }
            catch (Exception ex)
            {
                RuntimeStash.LoggerSource?.LogWarning(
                    $"Unexpected error enumerating types in assembly '{asm.FullName}': {ex}");
                continue;
            }

            var match = types.FirstOrDefault(t =>
                t is not null &&
                typeof(UnityEngine.Object).IsAssignableFrom(t) &&
                string.Equals(t.Name, shortName, StringComparison.OrdinalIgnoreCase));
            if (match is not null)
                return match;
        }

        return null;
    }

    private static GameObject? ExtractGameObject(UnityEngine.Object obj)
    {
#if SFM_MONO
        return obj switch
        {
            GameObject go => go,
            Component comp => comp.gameObject,
            _ => null,
        };
#else
        if (obj.TryCast<GameObject>() is { } go)
            return go;
        if (obj.TryCast<Component>() is { } comp)
            return comp.gameObject;
        return null;
#endif
    }

    private static Component? TryAsComponent(UnityEngine.Object obj)
    {
#if SFM_MONO
        return obj as Component;
#else
        return obj.TryCast<Component>();
#endif
    }

    private static Behaviour? TryAsBehaviour(Component comp)
    {
#if SFM_MONO
        return comp as Behaviour;
#else
        return comp.TryCast<Behaviour>();
#endif
    }

    private static string GetHierarchyPath(Transform transform)
    {
        var parts = new Stack<string>();
        for (var current = transform; current != null; current = current.parent)
            parts.Push(current.name);
        return string.Join("/", parts);
    }

    private static string GetShortName(string fullName)
    {
        var dot = fullName.LastIndexOf('.');
        return dot >= 0 ? fullName[(dot + 1)..] : fullName;
    }

    private static string? SafeRead(Func<string> reader)
    {
        try
        {
            return reader();
        }
#if SFM_MONO
        catch (UnityException)
        {
            return null;
        }
#else
        catch (Il2CppException)
        {
            return null;
        }
#endif
        catch (Exception ex)
        {
            RuntimeStash.LoggerSource?.LogWarning($"Unexpected error reading Unity property: {ex}");
            return null;
        }
    }
}
