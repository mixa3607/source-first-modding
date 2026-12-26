using System.Collections;
#if !SFM_MONO
using System.Collections.Concurrent;
#endif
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

namespace Sfm.Mods.RuntimeControl;

internal static class UnityValueSerializer
{
#if !SFM_MONO
    private static readonly ConcurrentDictionary<string, Type?> ClrTypeCache = new(StringComparer.Ordinal);
#endif

    public static JsonNode? SerializeValue(object? value, int depth = 2) =>
        SerializeValueCore(value, depth, []);

    internal static string GetRuntimeTypeName(object obj)
    {
#if !SFM_MONO
        if (GetIl2CppRuntimeFullName(obj) is { Length: > 0 } fullName)
            return fullName;
#endif
        return obj.GetType().FullName ?? obj.GetType().Name;
    }

    private static JsonNode SafeFloat(float v) =>
        float.IsNaN(v) || float.IsInfinity(v)
            ? JsonValue.Create(v.ToString(CultureInfo.InvariantCulture))
            : JsonValue.Create(v);

    private static JsonObject FormatVector3(Vector3 v) =>
        new() { ["x"] = SafeFloat(v.x), ["y"] = SafeFloat(v.y), ["z"] = SafeFloat(v.z) };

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

    private static string? GetIl2CppRuntimeFullName(object obj)
    {
        if (obj is not Il2CppObjectBase cppObj || cppObj.Pointer == IntPtr.Zero)
            return null;

        var sysObj = obj as Il2CppSystem.Object ?? cppObj.TryCast<Il2CppSystem.Object>();
        return sysObj?.GetIl2CppType()?.FullName;
    }
#endif

    private static IEnumerable<(string Name, Func<object, object?> Getter)> EnumerateReadableMembers(Type type)
    {
        const BindingFlags AccessFlags = BindingFlags.Instance | BindingFlags.DeclaredOnly | BindingFlags.Public;

        var hierarchy = new List<Type>();
        for (var current = type;
             current is not null && current != typeof(object) && current.FullName != "Il2CppInterop.Runtime.InteropTypes.Il2CppObjectBase";
             current = current.BaseType)
        {
            hierarchy.Add(current);
        }

        foreach (var declaring in hierarchy)
        {
            foreach (var prop in declaring.GetProperties(AccessFlags).OrderBy(p => p.Name, StringComparer.Ordinal))
            {
                if (prop.GetIndexParameters().Length > 0 || !prop.CanRead)
                    continue;
                if (IsDeprecatedOrDangerousProperty(declaring, prop.Name))
                    continue;
                if (prop.GetGetMethod(nonPublic: false) is null)
                    continue;

                yield return (prop.Name, instance => prop.GetValue(instance));
            }

            foreach (var field in declaring.GetFields(AccessFlags).OrderBy(f => f.Name, StringComparer.Ordinal))
            {
                if (field.Name.StartsWith("NativeFieldInfoPtr_", StringComparison.Ordinal) ||
                    field.Name.StartsWith("NativeMethodInfoPtr_", StringComparison.Ordinal) ||
                    field.Name.IndexOf("k__BackingField", StringComparison.Ordinal) >= 0)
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
        if (propertyName is "material" or "materials" && declaringType.Name.IndexOf("Renderer", StringComparison.Ordinal) >= 0)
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
            if (value is IDictionary dict)
            {
                if (depth <= 0)
                    return JsonValue.Create($"{GetRuntimeTypeName(value)} (count = {dict.Count})");

                var arr = new JsonArray();
                var count = 0;
                foreach (DictionaryEntry entry in dict)
                {
                    if (count >= 32)
                    {
                        arr.Add("... (truncated)");
                        break;
                    }

                    arr.Add(new JsonObject
                    {
                        ["key"] = SerializeValueCore(entry.Key, depth - 1, visitedIds),
                        ["value"] = SerializeValueCore(entry.Value, depth - 1, visitedIds),
                    });
                    count++;
                }

                return arr;
            }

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
            var memberCount = 0;
            foreach (var (name, getter) in EnumerateReadableMembers(value.GetType()))
            {
                if (memberCount >= 25)
                {
                    objNode["$truncated"] = true;
                    break;
                }

                try
                {
                    var memberValue = getter(value);
                    objNode[name] = SerializeValueCore(memberValue, depth - 1, visitedIds);
                    memberCount++;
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

            return memberCount > 0 ? objNode : JsonValue.Create(value.ToString() ?? GetRuntimeTypeName(value));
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
            JsonNode jn => jn.DeepClone(),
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
            float v => SafeFloat(v),
            double v => double.IsNaN(v) || double.IsInfinity(v) ? JsonValue.Create(v.ToString(CultureInfo.InvariantCulture)) : JsonValue.Create(v),
            decimal v => JsonValue.Create(v),
            Enum e => JsonValue.Create(e.ToString()),
            Vector2 v => new JsonObject { ["x"] = SafeFloat(v.x), ["y"] = SafeFloat(v.y) },
            Vector3 v => FormatVector3(v),
            Vector4 v => new JsonObject { ["x"] = SafeFloat(v.x), ["y"] = SafeFloat(v.y), ["z"] = SafeFloat(v.z), ["w"] = SafeFloat(v.w) },
            Vector2Int v => new JsonObject { ["x"] = v.x, ["y"] = v.y },
            Vector3Int v => new JsonObject { ["x"] = v.x, ["y"] = v.y, ["z"] = v.z },
            Quaternion q => new JsonObject { ["x"] = SafeFloat(q.x), ["y"] = SafeFloat(q.y), ["z"] = SafeFloat(q.z), ["w"] = SafeFloat(q.w) },
            Color col => new JsonObject { ["r"] = SafeFloat(col.r), ["g"] = SafeFloat(col.g), ["b"] = SafeFloat(col.b), ["a"] = SafeFloat(col.a) },
            Color32 col => new JsonObject { ["r"] = col.r, ["g"] = col.g, ["b"] = col.b, ["a"] = col.a },
            Rect r => new JsonObject { ["x"] = SafeFloat(r.x), ["y"] = SafeFloat(r.y), ["width"] = SafeFloat(r.width), ["height"] = SafeFloat(r.height) },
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
