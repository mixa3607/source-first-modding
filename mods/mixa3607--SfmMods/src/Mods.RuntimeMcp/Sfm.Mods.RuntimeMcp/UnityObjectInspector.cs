using System.Collections;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text.Json.Nodes;
using BepInEx;
using UnityEngine;
using UnityEngine.SceneManagement;
#if !SFM_MONO
using Il2CppInterop.Runtime;
using Il2CppInterop.Runtime.InteropTypes;
#endif

namespace Sfm.Mods.RuntimeMcp;

internal static class UnityObjectInspector
{
    private static readonly ConcurrentDictionary<string, Type?> ClrTypeCache = new(StringComparer.Ordinal);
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
                ["type"] = GetRuntimeTypeName(raw),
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
        target = RewrapToConcreteClrType(target);

        if (target is UnityEngine.Object uo && ExtractGameObject(uo) is { } go &&
            (target is GameObject || GetRuntimeTypeName(target) == "UnityEngine.GameObject"))
        {
            if (!string.IsNullOrWhiteSpace(componentSelector))
            {
                var selected = SelectComponent(go, componentSelector.Trim());
                return DescribeReflectedObject(RewrapToConcreteClrType(selected), includeNonPublic, clampedMembers);
            }

            return DescribeGameObject(go, clampedChildren);
        }

        return DescribeReflectedObject(target, includeNonPublic, clampedMembers);
    }

    public static JsonNode? SerializeValue(object? value, int depth = 2) =>
        SerializeValueCore(value, depth, []);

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
            catch
            {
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
                ["type"] = GetRuntimeTypeName(comp),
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
                ["position"] = FormatVector3(tr.position),
                ["localPosition"] = FormatVector3(tr.localPosition),
                ["localEulerAngles"] = FormatVector3(tr.localEulerAngles),
                ["localScale"] = FormatVector3(tr.localScale),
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
            ["type"] = GetRuntimeTypeName(target),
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

        var membersObj = new JsonObject();
        var seenNames = new HashSet<string>(StringComparer.Ordinal);
        var added = 0;
        var total = 0;

        foreach (var (name, getter) in EnumerateReadableMembers(target.GetType(), includeNonPublic))
        {
            if (!seenNames.Add(name))
                continue;

            total++;
            if (added >= maxMembers)
                continue;

            try
            {
                var memberVal = getter(target);
                membersObj[name] = SerializeValueCore(memberVal, depth: 1, []);
                added++;
            }
            catch (Exception ex)
            {
                var inner = ex is TargetInvocationException tie && tie.InnerException is not null ? tie.InnerException : ex;
                membersObj[name] = $"<error: {inner.GetType().Name}: {inner.Message}>";
                added++;
            }
        }

        result["members"] = membersObj;
        result["memberCount"] = added;
        result["totalMembers"] = total;
        result["membersTruncated"] = total > added;
        return result;
    }

    private static IEnumerable<(string Name, Func<object, object?> Getter)> EnumerateReadableMembers(
        Type type,
        bool includeNonPublic)
    {
        var accessFlags = BindingFlags.Instance | BindingFlags.DeclaredOnly | BindingFlags.Public |
                          (includeNonPublic ? BindingFlags.NonPublic : BindingFlags.Default);

        var hierarchy = new List<Type>();
        for (var current = type;
             current is not null && current != typeof(object) && current.FullName != "Il2CppInterop.Runtime.InteropTypes.Il2CppObjectBase";
             current = current.BaseType)
        {
            hierarchy.Add(current);
        }

        foreach (var declaring in hierarchy)
        {
            foreach (var prop in declaring.GetProperties(accessFlags).OrderBy(p => p.Name, StringComparer.Ordinal))
            {
                if (prop.GetIndexParameters().Length > 0 || !prop.CanRead)
                    continue;
                if (IsDeprecatedOrDangerousProperty(declaring, prop.Name))
                    continue;
                var getMethod = prop.GetGetMethod(nonPublic: includeNonPublic);
                if (getMethod is null)
                    continue;

                yield return (prop.Name, instance => prop.GetValue(instance));
            }

            foreach (var field in declaring.GetFields(accessFlags).OrderBy(f => f.Name, StringComparer.Ordinal))
            {
                if (field.Name.StartsWith("NativeFieldInfoPtr_", StringComparison.Ordinal) ||
                    field.Name.StartsWith("NativeMethodInfoPtr_", StringComparison.Ordinal) ||
                    field.Name.Contains("k__BackingField", StringComparison.Ordinal))
                {
                    continue;
                }

                yield return (field.Name, instance => field.GetValue(instance));
            }
        }
    }

    private static bool IsDeprecatedOrDangerousProperty(Type declaringType, string propertyName)
    {
        // Accessing Renderer.material / MeshFilter.mesh instantiates clones in Unity; prefer sharedMaterial / sharedMesh.
        if (propertyName is "material" or "materials" && declaringType.Name.Contains("Renderer", StringComparison.Ordinal))
            return true;
        if (propertyName is "mesh" && declaringType.Name == "MeshFilter")
            return true;
        return propertyName is "rigidbody" or "rigidbody2D" or "camera" or "light" or "animation" or "constantForce"
            or "renderer" or "audio" or "networkView" or "collider" or "collider2D" or "hingeJoint" or "particleSystem";
    }

    private static JsonNode? SerializeValueCore(object? value, int depth, HashSet<long> visitedIds)
    {
        if (value is null)
            return null;

        value = UnboxIl2CppPrimitiveOrString(value);
        if (value is null)
            return null;

        switch (value)
        {
            case string s:
                return JsonValue.Create(s);
            case bool b:
                return JsonValue.Create(b);
            case char c:
                return JsonValue.Create(c.ToString());
            case byte v:
                return JsonValue.Create(v);
            case sbyte v:
                return JsonValue.Create(v);
            case short v:
                return JsonValue.Create(v);
            case ushort v:
                return JsonValue.Create(v);
            case int v:
                return JsonValue.Create(v);
            case uint v:
                return JsonValue.Create(v);
            case long v:
                return JsonValue.Create(v);
            case ulong v:
                return JsonValue.Create(v);
            case float v:
                return float.IsNaN(v) || float.IsInfinity(v) ? JsonValue.Create(v.ToString(CultureInfo.InvariantCulture)) : JsonValue.Create(v);
            case double v:
                return double.IsNaN(v) || double.IsInfinity(v) ? JsonValue.Create(v.ToString(CultureInfo.InvariantCulture)) : JsonValue.Create(v);
            case decimal v:
                return JsonValue.Create(v);
            case Enum e:
                return JsonValue.Create(e.ToString());
            case Vector2 v:
                return new JsonObject { ["x"] = v.x, ["y"] = v.y };
            case Vector3 v:
                return FormatVector3(v);
            case Vector4 v:
                return new JsonObject { ["x"] = v.x, ["y"] = v.y, ["z"] = v.z, ["w"] = v.w };
            case Vector2Int v:
                return new JsonObject { ["x"] = v.x, ["y"] = v.y };
            case Vector3Int v:
                return new JsonObject { ["x"] = v.x, ["y"] = v.y, ["z"] = v.z };
            case Quaternion q:
                return new JsonObject { ["x"] = q.x, ["y"] = q.y, ["z"] = q.z, ["w"] = q.w };
            case Color col:
                return new JsonObject { ["r"] = col.r, ["g"] = col.g, ["b"] = col.b, ["a"] = col.a };
            case Color32 col:
                return new JsonObject { ["r"] = col.r, ["g"] = col.g, ["b"] = col.b, ["a"] = col.a };
            case Rect r:
                return new JsonObject { ["x"] = r.x, ["y"] = r.y, ["width"] = r.width, ["height"] = r.height };
            case Bounds b:
                return new JsonObject { ["center"] = FormatVector3(b.center), ["size"] = FormatVector3(b.size) };
            case Scene sc:
                return new JsonObject { ["name"] = sc.name, ["path"] = sc.path, ["isLoaded"] = sc.isLoaded };
            case Type t:
                return JsonValue.Create(t.FullName ?? t.Name);
        }

        if (value is UnityEngine.Object uo)
        {
            if (uo == null)
                return null;

            return new JsonObject
            {
                ["instanceId"] = uo.GetInstanceID(),
                ["name"] = uo.name,
                ["type"] = GetRuntimeTypeName(uo),
            };
        }

        var identityKey = GetObjectIdentityKey(value);
        if (identityKey != 0 && !visitedIds.Add(identityKey))
            return JsonValue.Create($"<cycle: {GetRuntimeTypeName(value)}>");

        try
        {
            if (TryEnumerateItems(value, maxItems: 32, out var items, out var truncated))
            {
                if (depth <= 0)
                    return JsonValue.Create($"{GetRuntimeTypeName(value)} (count >= {items.Count})");

                var arr = new JsonArray();
                foreach (var elem in items)
                    arr.Add(SerializeValueCore(elem, depth - 1, visitedIds));
                if (truncated)
                    arr.Add("... (truncated)");
                return arr;
            }

            if (depth <= 0)
                return JsonValue.Create(value.ToString() ?? GetRuntimeTypeName(value));

            value = RewrapToConcreteClrType(value);
            var objNode = new JsonObject
            {
                ["$type"] = GetRuntimeTypeName(value),
            };
            var count = 0;
            foreach (var (name, getter) in EnumerateReadableMembers(value.GetType(), includeNonPublic: false))
            {
                if (count >= 25)
                {
                    objNode["$truncated"] = true;
                    break;
                }

                try
                {
                    objNode[name] = SerializeValueCore(getter(value), depth - 1, visitedIds);
                    count++;
                }
                catch
                {
                    // Skip throwing property getters in nested value previews.
                }
            }

            return count > 0 ? objNode : JsonValue.Create(value.ToString() ?? GetRuntimeTypeName(value));
        }
        finally
        {
            if (identityKey != 0)
                visitedIds.Remove(identityKey);
        }
    }

    private static object? UnboxIl2CppPrimitiveOrString(object? value)
    {
#if !SFM_MONO
        if (value is Il2CppSystem.Object sysObj && value is not UnityEngine.Object)
        {
            if (sysObj.Pointer == IntPtr.Zero)
                return null;

            return sysObj.GetIl2CppType().FullName switch
            {
                "System.String" => IL2CPP.Il2CppStringToManaged(sysObj.Pointer),
                "System.Boolean" => sysObj.Unbox<bool>(),
                "System.Byte" => sysObj.Unbox<byte>(),
                "System.SByte" => sysObj.Unbox<sbyte>(),
                "System.Int16" => sysObj.Unbox<short>(),
                "System.UInt16" => sysObj.Unbox<ushort>(),
                "System.Int32" => sysObj.Unbox<int>(),
                "System.UInt32" => sysObj.Unbox<uint>(),
                "System.Int64" => sysObj.Unbox<long>(),
                "System.UInt64" => sysObj.Unbox<ulong>(),
                "System.Single" => sysObj.Unbox<float>(),
                "System.Double" => sysObj.Unbox<double>(),
                "System.Char" => sysObj.Unbox<char>(),
                _ => value,
            };
        }
#endif
        return value;
    }

    private static bool TryEnumerateItems(object value, int maxItems, out List<object?> items, out bool truncated)
    {
        items = [];
        truncated = false;

        if (value is IDictionary dict)
        {
            foreach (DictionaryEntry entry in dict)
            {
                if (items.Count >= maxItems)
                {
                    truncated = true;
                    break;
                }

                items.Add(new JsonObject
                {
                    ["key"] = SerializeValueCore(entry.Key, 1, []),
                    ["value"] = SerializeValueCore(entry.Value, 1, []),
                });
            }

            return true;
        }

        if (value is IEnumerable enumerable and not string)
        {
            foreach (var elem in enumerable)
            {
                if (items.Count >= maxItems)
                {
                    truncated = true;
                    break;
                }

                items.Add(elem);
            }

            return true;
        }

        if (TryEnumerateIl2CppItems(value, maxItems, items, out truncated))
            return true;

        return false;
    }

    private static bool TryEnumerateIl2CppItems(object value, int maxItems, List<object?> items, out bool truncated)
    {
        truncated = false;
#if !SFM_MONO
        if (value is Il2CppObjectBase cppObj && cppObj.TryCast<Il2CppSystem.Collections.IEnumerable>() is { } il2CppEnum)
        {
            foreach (var elem in il2CppEnum)
            {
                if (items.Count >= maxItems)
                {
                    truncated = true;
                    break;
                }

                items.Add(elem);
            }

            return true;
        }
#else
        _ = value;
        _ = maxItems;
        _ = items;
#endif
        return false;
    }

    private static long GetObjectIdentityKey(object value)
    {
        if (value.GetType().IsValueType)
            return 0;

        return GetReferenceIdentityKey(value);
    }

    private static long GetReferenceIdentityKey(object value)
    {
#if !SFM_MONO
        if (value is Il2CppObjectBase cppObj)
            return cppObj.Pointer.ToInt64();
#endif
        return RuntimeHelpers.GetHashCode(value);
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
                        string.Equals(GetRuntimeTypeName(c), selector, StringComparison.OrdinalIgnoreCase) ||
                        string.Equals(GetShortName(GetRuntimeTypeName(c)), selector, StringComparison.OrdinalIgnoreCase))
                    ?? components.FirstOrDefault(c =>
                        GetRuntimeTypeName(c).IndexOf(selector, StringComparison.OrdinalIgnoreCase) >= 0);

        return match ?? throw new InvalidOperationException(
            $"Component matching '{selector}' was not found on GameObject '{go.name}'.");
    }

    private static Type ResolveUnityObjectSearchType(string? requestedType)
    {
        if (string.IsNullOrWhiteSpace(requestedType))
            return typeof(GameObject);

        var name = requestedType.Trim();
        var candidate = FindClrType(name)
                        ?? FindClrType($"UnityEngine.{name}")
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

    internal static string GetRuntimeTypeName(object obj)
    {
#if !SFM_MONO
        if (GetIl2CppRuntimeFullName(obj) is { Length: > 0 } fullName)
            return fullName;
#endif
        return obj.GetType().FullName ?? obj.GetType().Name;
    }

    private static object RewrapToConcreteClrType(object obj)
    {
#if !SFM_MONO
        if (obj is Il2CppObjectBase cppObj &&
            cppObj.Pointer != IntPtr.Zero &&
            GetIl2CppRuntimeFullName(obj) is { Length: > 0 } runtimeName &&
            !string.Equals(obj.GetType().FullName, runtimeName, StringComparison.Ordinal))
        {
            var clrType = FindClrType(runtimeName);
            if (clrType is not null &&
                !clrType.IsGenericTypeDefinition &&
                typeof(Il2CppObjectBase).IsAssignableFrom(clrType))
            {
                var ctor = clrType.GetConstructor([typeof(IntPtr)]);
                if (ctor is not null)
                    return ctor.Invoke([cppObj.Pointer]);
            }
        }
#endif
        return obj;
    }

#if !SFM_MONO
    private static string? GetIl2CppRuntimeFullName(object obj)
    {
        if (obj is not Il2CppObjectBase cppObj || cppObj.Pointer == IntPtr.Zero)
            return null;

        var sysObj = obj as Il2CppSystem.Object ?? cppObj.TryCast<Il2CppSystem.Object>();
        return sysObj?.GetIl2CppType()?.FullName;
    }
#endif

    private static Type? FindClrType(string fullName) =>
        ClrTypeCache.GetOrAdd(fullName, static key =>
        {
            foreach (var asm in AppDomain.CurrentDomain.GetAssemblies())
            {
                try
                {
                    var found = asm.GetType(key, throwOnError: false, ignoreCase: false)
                                ?? asm.GetType($"Il2Cpp.{key}", throwOnError: false, ignoreCase: false);
                    if (found is not null)
                        return found;
                }
                catch
                {
                    // Dynamic/broken assemblies can fail type lookup.
                }
            }

            return null;
        });

    private static Type? FindShortUnityObjectType(string shortName)
    {
        foreach (var asm in AppDomain.CurrentDomain.GetAssemblies())
        {
            Type[] types;
            try
            {
                types = asm.GetTypes();
            }
            catch (ReflectionTypeLoadException ex)
            {
                types = ex.Types.Where(t => t is not null).ToArray()!;
            }
            catch
            {
                continue;
            }

            var match = types.FirstOrDefault(t =>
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

    private static JsonObject FormatVector3(Vector3 v) =>
        new() { ["x"] = v.x, ["y"] = v.y, ["z"] = v.z };

    private static string? SafeRead(Func<string> reader)
    {
        try
        {
            return reader();
        }
        catch
        {
            return null;
        }
    }
}
