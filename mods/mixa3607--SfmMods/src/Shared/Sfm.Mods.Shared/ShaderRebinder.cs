using BepInEx.Logging;
using UnityEngine;

namespace Sfm.Mods.Shared;

/// <summary>
///     Rebinds shaders on materials loaded from external AssetBundles against live shaders in the running player.
/// </summary>
public static class ShaderRebinder
{
    private const string ErrorShaderName = "Hidden/InternalErrorShader";

    private static readonly string[] DefaultFallbackShaderNames =
    [
        "Universal Render Pipeline/Simple Lit",
        "Standard",
    ];

    /// <summary>
    ///     Rebinds all renderer materials beneath <paramref name="root" /> to live game shaders when available.
    /// </summary>
    /// <param name="root">Root GameObject of an instantiated AssetBundle prefab.</param>
    /// <param name="donorRoot">Optional live GameObject whose renderer shaders seed the cache.</param>
    /// <param name="fallbackShaderNames">
    ///     Ordered shader names used when a material's shader is unsupported and no exact live match exists.
    ///     Defaults to common URP and Built-in shaders when omitted.
    /// </param>
    /// <param name="logger">Optional logger for diagnostics.</param>
    /// <returns>Number of materials whose shader reference was updated.</returns>
    public static int RebindGameObject(
        GameObject root,
        GameObject? donorRoot = null,
        IReadOnlyList<string>? fallbackShaderNames = null,
        ManualLogSource? logger = null)
    {
        var shaderCache = CollectLiveShaders(donorRoot);
        var reboundCount = 0;

        var renderers = root.GetComponentsInChildren<Renderer>(true);
        foreach (var renderer in renderers)
        {
            if (renderer == null)
                continue;

            var materials = renderer.sharedMaterials;
            if (materials == null)
                continue;

            foreach (var material in materials)
            {
                if (material == null)
                    continue;

                if (RebindMaterial(material, shaderCache, fallbackShaderNames, logger))
                    reboundCount++;
            }
        }

        return reboundCount;
    }

    /// <summary>
    ///     Rebinds a single material to the matching live shader if loaded, falling back to a supported shader if broken.
    /// </summary>
    /// <param name="material">Material to inspect and rebind.</param>
    /// <param name="shaderCache">Map of live shader names to loaded <see cref="Shader" /> objects.</param>
    /// <param name="fallbackShaderNames">
    ///     Ordered shader names used when the material's shader is unsupported and no exact live match exists.
    ///     Defaults to common URP and Built-in shaders when omitted.
    /// </param>
    /// <param name="logger">Optional logger for diagnostics.</param>
    /// <returns><see langword="true" /> if the material's shader reference was replaced.</returns>
    public static bool RebindMaterial(
        Material material,
        IReadOnlyDictionary<string, Shader> shaderCache,
        IReadOnlyList<string>? fallbackShaderNames = null,
        ManualLogSource? logger = null)
    {
        var currentShader = material.shader;
        var shaderName = currentShader != null ? currentShader.name : string.Empty;
        var isBroken = currentShader == null
                       || !currentShader.isSupported
                       || string.Equals(shaderName, ErrorShaderName, StringComparison.Ordinal);

        if (!string.IsNullOrEmpty(shaderName)
            && shaderCache.TryGetValue(shaderName, out var liveShader)
            && liveShader != null
            && liveShader != currentShader)
        {
            var renderQueue = material.renderQueue;
            material.shader = liveShader;
            material.renderQueue = renderQueue;
            return true;
        }

        if (!isBroken)
            return false;

        foreach (var fallbackName in fallbackShaderNames ?? DefaultFallbackShaderNames)
        {
            if (string.IsNullOrEmpty(fallbackName))
                continue;

            if (!shaderCache.TryGetValue(fallbackName, out var fallback) || fallback == null)
                continue;

            var renderQueue = material.renderQueue;
            material.shader = fallback;
            material.renderQueue = renderQueue;
            logger?.LogWarning(
                $"Material '{material.name}' had unsupported shader '{shaderName}'; rebound to '{fallback.name}'.");
            return true;
        }

        logger?.LogWarning(
            $"Material '{material.name}' has unsupported shader '{shaderName}' and no fallback shader was found.");
        return false;
    }

    /// <summary>
    ///     Collects currently loaded supported shaders from Unity resources and an optional live donor hierarchy.
    /// </summary>
    /// <param name="donorRoot">Optional live GameObject to scan first for active shaders.</param>
    /// <returns>Dictionary keyed by shader name.</returns>
    public static Dictionary<string, Shader> CollectLiveShaders(GameObject? donorRoot = null)
    {
        var result = new Dictionary<string, Shader>(StringComparer.Ordinal);

        if (donorRoot != null)
        {
            var donorRenderers = donorRoot.GetComponentsInChildren<Renderer>(true);
            foreach (var renderer in donorRenderers)
            {
                if (renderer == null || renderer.sharedMaterials == null)
                    continue;

                foreach (var material in renderer.sharedMaterials)
                {
                    if (material == null)
                        continue;

                    TryRegisterShader(result, material.shader);
                }
            }
        }

        var loadedShaders = Resources.FindObjectsOfTypeAll<Shader>();
        if (loadedShaders != null)
        {
            foreach (var shader in loadedShaders)
                TryRegisterShader(result, shader);
        }

        return result;
    }

    private static void TryRegisterShader(Dictionary<string, Shader> map, Shader? shader)
    {
        if (shader == null || !shader.isSupported)
            return;

        var name = shader.name;
        if (string.IsNullOrEmpty(name) || string.Equals(name, ErrorShaderName, StringComparison.Ordinal))
            return;

        map.TryAdd(name, shader);
    }
}
