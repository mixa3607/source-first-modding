using BepInEx.Logging;
using UnityEngine;

namespace Sfm.Mods.Shared;

/// <summary>
///     Loads and caches Unity AssetBundles using IL2CPP-safe APIs and pins loaded assets against scene unloads.
/// </summary>
public static class ModAssetBundleLoader
{
    private static readonly Dictionary<string, AssetBundle> LoadedBundles =
        new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    ///     Resolves a relative asset path located next to a plugin assembly.
    /// </summary>
    /// <param name="pluginAssemblyLocation">Full file path of the plugin assembly.</param>
    /// <param name="relativePath">Relative path beneath the plugin directory.</param>
    /// <returns>Normalized absolute path to the asset file.</returns>
    public static string ResolvePluginAssetPath(string pluginAssemblyLocation, string relativePath)
    {
        var directory = Path.GetDirectoryName(pluginAssemblyLocation)
                        ?? throw new InvalidOperationException(
                            $"Cannot determine directory for assembly path '{pluginAssemblyLocation}'.");
        return Path.GetFullPath(Path.Combine(directory, relativePath));
    }

    /// <summary>
    ///     Loads an <see cref="AssetBundle" /> from disk or returns the cached instance if already loaded.
    /// </summary>
    /// <param name="bundlePath">Absolute path to the AssetBundle file.</param>
    /// <param name="logger">Optional logger for diagnostics.</param>
    /// <returns>The loaded <see cref="AssetBundle" />, or <see langword="null" /> if loading fails.</returns>
    public static AssetBundle? LoadBundle(string bundlePath, ManualLogSource? logger = null)
    {
        var fullPath = Path.GetFullPath(bundlePath);
        if (LoadedBundles.TryGetValue(fullPath, out var existing) && existing != null)
            return existing;

        if (!File.Exists(fullPath))
        {
            logger?.LogError($"AssetBundle file not found: {fullPath}");
            return null;
        }

        var bundle = AssetBundle.LoadFromFile(fullPath);
        if (bundle == null)
        {
            logger?.LogError($"AssetBundle.LoadFromFile returned null for: {fullPath}");
            return null;
        }

        LoadedBundles[fullPath] = bundle;
        logger?.LogInfo($"Loaded AssetBundle '{Path.GetFileName(fullPath)}' from {fullPath}");
        return bundle;
    }

    /// <summary>
    ///     Loads a typed asset from an <see cref="AssetBundle" /> and marks it with
    ///     <see cref="HideFlags.DontUnloadUnusedAsset" /> so scene transitions do not unload it.
    /// </summary>
    /// <typeparam name="T">Unity asset type to load.</typeparam>
    /// <param name="bundle">Loaded AssetBundle.</param>
    /// <param name="assetName">Asset name or path inside the bundle.</param>
    /// <param name="logger">Optional logger for missing asset diagnostics.</param>
    /// <returns>The loaded asset, or <see langword="null" /> if not found.</returns>
    public static T? LoadAsset<T>(AssetBundle bundle, string assetName, ManualLogSource? logger = null)
        where T : UnityEngine.Object
    {
        var asset = bundle.LoadAsset<T>(assetName);
        if (asset == null)
        {
            logger?.LogWarning($"Asset '{assetName}' ({typeof(T).Name}) was not found in bundle '{bundle.name}'.");
            return null;
        }

        asset.hideFlags |= HideFlags.DontUnloadUnusedAsset;
        return asset;
    }
}
