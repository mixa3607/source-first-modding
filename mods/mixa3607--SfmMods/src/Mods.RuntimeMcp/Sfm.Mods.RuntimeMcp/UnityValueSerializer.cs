using System.Collections;
using System.Collections.Concurrent;
using System.Globalization;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text.Json.Nodes;
using UnityEngine;
using UnityEngine.SceneManagement;
#if !SFM_MONO
using Il2CppInterop.Runtime;
using Il2CppInterop.Runtime.InteropTypes;
#endif

namespace Sfm.Mods.RuntimeMcp;

internal static class UnityValueSerializer
{
    private static readonly ConcurrentDictionary<string, Type?> ClrTypeCache = new(StringComparer.Ordinal);

    public static JsonNode? SerializeValue(object? value, int depth = 2) =>
        SerializeValueCore(value, depth, []);

    public static JsonObject SerializeObjectMembers(
        object target,
        bool includeNonPublic,
        int maxMembers,
        out int added,
        out int total)
    {
        var membersObj = new JsonObject();
        var seenNames = new HashSet<string>(StringComparer.Ordinal);
        added = 0;
        total = 0;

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

        return membersObj;
    }

    public static JsonObject FormatVector3(Vector3 v) =>
        new() { ["x"] = v.x, ["y"] = v.y, ["z"] = v.z };

    internal static string GetRuntimeTypeName(object obj)
    {
#if !SFM_MONO
        if (GetIl2CppRuntimeFullName(obj) is { Length: > 0 } fullName)
            return fullName;
#endif
        return obj.GetType().FullName ?? obj.GetType().Name;
    }

    internal static object RewrapToConcreteClrType(object obj)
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

    internal static Type? FindClrType(string fullName) =>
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
                catch (Exception ex) when (ex is ReflectionTypeLoadException or TypeLoadException or FileNotFoundException or FileLoadException or BadImageFormatException or NotSupportedException)
                {
                    // Dynamic/incomplete assemblies can fail type lookup.
                }
                catch (Exception ex)
                {
                    RuntimeStash.LoggerSource?.LogWarning(
                        $"Unexpected error resolving CLR type '{key}' in assembly '{asm.FullName}': {ex}");
                }
            }

            return null;
        });

#if !SFM_MONO
    private static string? GetIl2CppRuntimeFullName(object obj)
    {
        if (obj is not Il2CppObjectBase cppObj || cppObj.Pointer == IntPtr.Zero)
            return null;

        var sysObj = obj as Il2CppSystem.Object ?? cppObj.TryCast<Il2CppSystem.Object>();
        return sysObj?.GetIl2CppType()?.FullName;
    }
#endif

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

        if (TrySerializePrimitiveOrKnown(value, out var knownNode))
            return knownNode;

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
                    var memberValue = getter(value);
                    objNode[name] = SerializeValueCore(memberValue, depth - 1, visitedIds);
                    count++;
                }
                catch (Exception ex) when (ex is TargetInvocationException or NotSupportedException or InvalidOperationException or FieldAccessException
#if !SFM_MONO
                                           or Il2CppException
#endif
                                          )
                {
                    // Skip throwing property getters, enumerators, or IL2CPP wrappers in nested value previews.
                }
                catch (Exception ex)
                {
                    RuntimeStash.LoggerSource?.LogWarning(
                        $"Unexpected error serializing nested member '{value.GetType().FullName}.{name}': {ex}");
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

    private static bool TrySerializePrimitiveOrKnown(object value, out JsonNode? node)
    {
        node = value switch
        {
            string s => JsonValue.Create(s),
            bool b => JsonValue.Create(b),
            char c => JsonValue.Create(c.ToString()),
            byte v => JsonValue.Create(v),
            sbyte v => JsonValue.Create(v),
            short v => JsonValue.Create(v),
            ushort v => JsonValue.Create(v),
            int v => JsonValue.Create(v),
            uint v => JsonValue.Create(v),
            long v => JsonValue.Create(v),
            ulong v => JsonValue.Create(v),
            float v => float.IsNaN(v) || float.IsInfinity(v) ? JsonValue.Create(v.ToString(CultureInfo.InvariantCulture)) : JsonValue.Create(v),
            double v => double.IsNaN(v) || double.IsInfinity(v) ? JsonValue.Create(v.ToString(CultureInfo.InvariantCulture)) : JsonValue.Create(v),
            decimal v => JsonValue.Create(v),
            Enum e => JsonValue.Create(e.ToString()),
            Vector2 v => new JsonObject { ["x"] = v.x, ["y"] = v.y },
            Vector3 v => FormatVector3(v),
            Vector4 v => new JsonObject { ["x"] = v.x, ["y"] = v.y, ["z"] = v.z, ["w"] = v.w },
            Vector2Int v => new JsonObject { ["x"] = v.x, ["y"] = v.y },
            Vector3Int v => new JsonObject { ["x"] = v.x, ["y"] = v.y, ["z"] = v.z },
            Quaternion q => new JsonObject { ["x"] = q.x, ["y"] = q.y, ["z"] = q.z, ["w"] = q.w },
            Color col => new JsonObject { ["r"] = col.r, ["g"] = col.g, ["b"] = col.b, ["a"] = col.a },
            Color32 col => new JsonObject { ["r"] = col.r, ["g"] = col.g, ["b"] = col.b, ["a"] = col.a },
            Rect r => new JsonObject { ["x"] = r.x, ["y"] = r.y, ["width"] = r.width, ["height"] = r.height },
            Bounds b => new JsonObject { ["center"] = FormatVector3(b.center), ["size"] = FormatVector3(b.size) },
            Scene sc => new JsonObject { ["name"] = sc.name, ["path"] = sc.path, ["isLoaded"] = sc.isLoaded },
            Type t => JsonValue.Create(t.FullName ?? t.Name),
            _ => null,
        };
        return node is not null;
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

        return TryEnumerateIl2CppItems(value, maxItems, items, out truncated);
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
}
