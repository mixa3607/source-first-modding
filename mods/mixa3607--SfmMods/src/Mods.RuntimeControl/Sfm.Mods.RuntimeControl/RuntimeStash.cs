extern alias JbAnnotations;
using System.Collections.Concurrent;
using BepInEx.Logging;
using JbAnnotations::JetBrains.Annotations;
#if !SFM_MONO
using Il2CppInterop.Runtime.InteropTypes;
#endif

namespace Sfm.Mods.RuntimeControl;

/// <summary>
///     Shared in-memory key-value stash and logging helper available to <c>profile exec-cs</c> scripts across calls.
/// </summary>
[UsedImplicitly(ImplicitUseTargetFlags.WithMembers)]
public static class RuntimeStash
{
    private static readonly ConcurrentDictionary<string, object?> Values = new(StringComparer.Ordinal);
    internal static ManualLogSource? LoggerSource;
    internal static RuntimeLogBuffer? LogBuffer;

    /// <summary>
    ///     Gets the snapshot of keys currently stored in the runtime stash.
    /// </summary>
    public static IReadOnlyList<string> Keys =>
        Values.Keys.OrderBy(k => k, StringComparer.Ordinal).ToArray();

    /// <summary>
    ///     Stores or replaces a value in the runtime stash under <paramref name="key" />.
    /// </summary>
    /// <param name="key">Non-empty stash key.</param>
    /// <param name="value">Object reference or value to retain across calls.</param>
    public static void Set(string key, object? value)
    {
        if (string.IsNullOrWhiteSpace(key))
            throw new ArgumentException("Stash key must not be empty.", nameof(key));

        Values[key] = value;
    }

    /// <summary>
    ///     Reads an untyped value from the runtime stash, or <see langword="null" /> when not present.
    /// </summary>
    /// <param name="key">Stash key to look up.</param>
    /// <returns>The stored object, or <see langword="null" />.</returns>
    public static object? Get(string key) =>
        Values.TryGetValue(key, out var value) ? value : null;

    /// <summary>
    ///     Attempts to look up an untyped value in the runtime stash.
    /// </summary>
    /// <param name="key">Stash key to look up.</param>
    /// <param name="value">Receives the stored value if found.</param>
    /// <returns><see langword="true" /> when the key exists in the stash.</returns>
    public static bool TryGet(string key, out object? value) =>
        Values.TryGetValue(key, out value);

    /// <summary>
    ///     Reads a typed value from the runtime stash, performing an IL2CPP native cast when required.
    /// </summary>
    /// <typeparam name="T">Expected value or wrapper type.</typeparam>
    /// <param name="key">Stash key to look up.</param>
    /// <returns>The stored value cast to <typeparamref name="T" />, or <see langword="default" />.</returns>
    public static T? Get<T>(string key)
    {
        if (!Values.TryGetValue(key, out var value) || value is null)
            return default;

        if (value is T direct)
            return direct;

        if (TryCastIl2CppValue<T>(value, out var casted))
            return casted;

        return (T)value;
    }

    private static bool TryCastIl2CppValue<T>(object value, out T? casted)
    {
#if !SFM_MONO
        if (value is Il2CppObjectBase cppObj && typeof(Il2CppObjectBase).IsAssignableFrom(typeof(T)))
        {
            var castMethod = typeof(Il2CppObjectBase).GetMethod(nameof(Il2CppObjectBase.TryCast))?.MakeGenericMethod(typeof(T));
            if (castMethod?.Invoke(cppObj, null) is T typed)
            {
                casted = typed;
                return true;
            }
        }
#else
        _ = value;
#endif
        casted = default;
        return false;
    }

    /// <summary>
    ///     Removes a single entry from the runtime stash.
    /// </summary>
    /// <param name="key">Stash key to remove.</param>
    /// <returns><see langword="true" /> if the key was found and removed.</returns>
    public static bool Remove(string key) =>
        Values.TryRemove(key, out _);

    /// <summary>
    ///     Removes all entries from the runtime stash.
    /// </summary>
    public static void Clear() =>
        Values.Clear();

    /// <summary>
    ///     Writes an informational message to the BepInEx log and captures it in the active <c>profile exec-cs</c> result.
    /// </summary>
    /// <param name="message">Value or text to log.</param>
    public static void Log(object? message)
    {
        var text = message?.ToString() ?? "null";
        if (LoggerSource is not null)
            LoggerSource.LogInfo(text);
        else
            LogBuffer?.RecordManual("RuntimeEval", "Info", text);
    }
}
