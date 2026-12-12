#if SFM_HAS_TMP
using System;
using System.Collections.Generic;
using TMPro;
using UnityEditor;
using UnityEngine;

public static class SfmFixDynamicFonts
{
    public static void Run()
    {
        string[] fontGuids = AssetDatabase.FindAssets("t:TMP_FontAsset");
        var fixedAtlases = new Dictionary<string, Texture2D>(StringComparer.Ordinal);
        int fixedCount = 0;

        foreach (string guid in fontGuids)
        {
            string path = AssetDatabase.GUIDToAssetPath(guid);
            TMP_FontAsset font = AssetDatabase.LoadAssetAtPath<TMP_FontAsset>(path);
            if (font == null) continue;
            if (font.atlasPopulationMode != AtlasPopulationMode.Dynamic) continue;

            Texture2D[] atlases = font.atlasTextures;
            bool needsFix = atlases == null || atlases.Length == 0 || atlases[0] == null;
            if (!needsFix) continue;

            int width = font.atlasWidth > 0 ? font.atlasWidth : 1024;
            int height = font.atlasHeight > 0 ? font.atlasHeight : 1024;
            Texture2D tex = new Texture2D(width, height, TextureFormat.Alpha8, false);
            tex.name = font.name + " Atlas";
            Color32[] clear = new Color32[width * height];
            tex.SetPixels32(clear);
            tex.Apply(false, false);

            AssetDatabase.AddObjectToAsset(tex, font);

            SerializedObject so = new SerializedObject(font);
            SerializedProperty atlasTexturesProp = so.FindProperty("m_AtlasTextures");
            if (atlasTexturesProp != null)
            {
                atlasTexturesProp.arraySize = 1;
                atlasTexturesProp.GetArrayElementAtIndex(0).objectReferenceValue = tex;
            }
            SerializedProperty atlasTextureProp = so.FindProperty("m_AtlasTexture");
            if (atlasTextureProp != null)
            {
                atlasTextureProp.objectReferenceValue = tex;
            }
            SerializedProperty atlasIndexProp = so.FindProperty("m_AtlasTextureIndex");
            if (atlasIndexProp != null)
            {
                atlasIndexProp.intValue = 0;
            }
            so.ApplyModifiedPropertiesWithoutUndo();

            if (font.material != null)
            {
                font.material.SetTexture(ShaderUtilities.ID_MainTex, tex);
                EditorUtility.SetDirty(font.material);
            }

            EditorUtility.SetDirty(font);
            fixedAtlases[font.name] = tex;
            fixedCount++;
            Debug.Log($"[SfmFixDynamicFonts] Fixed dynamic atlas on '{path}' ({width}x{height})");
        }

        // Rebind secondary TMP material presets (e.g., "<FontName> Overlay.mat") whose _MainTex was dangling.
        int fixedPresets = 0;
        int unresolvedPresets = 0;
        if (fixedAtlases.Count > 0)
        {
            string[] matGuids = AssetDatabase.FindAssets("t:Material");
            foreach (string matGuid in matGuids)
            {
                string matPath = AssetDatabase.GUIDToAssetPath(matGuid);
                Material mat = AssetDatabase.LoadAssetAtPath<Material>(matPath);
                if (mat == null || mat.shader == null) continue;
                if (!mat.shader.name.StartsWith("TextMeshPro/", StringComparison.Ordinal)) continue;
                if (!mat.HasProperty(ShaderUtilities.ID_MainTex) || mat.GetTexture(ShaderUtilities.ID_MainTex) != null) continue;

                Texture2D matchedAtlas = null;
                int bestLen = -1;
                foreach (var kv in fixedAtlases)
                {
                    if (mat.name.StartsWith(kv.Key, StringComparison.OrdinalIgnoreCase) && kv.Key.Length > bestLen)
                    {
                        matchedAtlas = kv.Value;
                        bestLen = kv.Key.Length;
                    }
                }

                if (matchedAtlas != null)
                {
                    mat.SetTexture(ShaderUtilities.ID_MainTex, matchedAtlas);
                    EditorUtility.SetDirty(mat);
                    fixedPresets++;
                    Debug.Log($"[SfmFixDynamicFonts] Rebound secondary TMP preset '{matPath}' -> '{matchedAtlas.name}'");
                }
                else
                {
                    unresolvedPresets++;
                    Debug.LogWarning($"[SfmFixDynamicFonts] TMP material '{matPath}' still has missing _MainTex.");
                }
            }
        }

        AssetDatabase.SaveAssets();
        AssetDatabase.Refresh();
        Debug.Log($"[SfmFixDynamicFonts] Done: fixedFonts={fixedCount}, fixedPresets={fixedPresets}, unresolvedPresets={unresolvedPresets}");

        if (Application.isBatchMode)
            EditorApplication.Exit(0);
    }
}
#else
using UnityEditor;
using UnityEngine;

public static class SfmFixDynamicFonts
{
    public static void Run()
    {
        Debug.Log("[SfmFixDynamicFonts] TextMeshPro package is not installed; skipping.");
        if (Application.isBatchMode)
            EditorApplication.Exit(0);
    }
}
#endif
