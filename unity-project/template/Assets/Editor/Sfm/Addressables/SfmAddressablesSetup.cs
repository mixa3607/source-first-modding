using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using UnityEditor;
using UnityEditor.AddressableAssets;
using UnityEditor.AddressableAssets.Build;
using UnityEditor.AddressableAssets.Settings;
using UnityEditor.AddressableAssets.Settings.GroupSchemas;
using UnityEngine;

[InitializeOnLoad]
public static class SfmAddressablesSetup
{
    private const string LocalizationSettingsTypeName = "UnityEngine.Localization.Settings.LocalizationSettings";
    private const string LocaleTypeName = "UnityEngine.Localization.Locale";

    static SfmAddressablesSetup()
    {
        SfmBuildTools.BuildAddressablesHandler = BuildPlayerContent;
    }

    public static bool BuildPlayerContent()
    {
        if (!AddressableAssetSettingsDefaultObject.SettingsExists)
            return true;

        Debug.Log("[SfmBuild] Building Addressables player content...");
        AddressablesPlayerBuildResult addrResult;
        AddressableAssetSettings.BuildPlayerContent(out addrResult);
        if (!string.IsNullOrEmpty(addrResult.Error))
        {
            Debug.LogError($"[SfmBuild] Addressables build FAILED: {addrResult.Error}");
            return false;
        }

        Debug.Log($"[SfmBuild] Addressables built cleanly in {addrResult.Duration:F1}s (output='{addrResult.OutputPath}').");
        return true;
    }

    [Serializable]
    private sealed class ManifestEntry
    {
        public string group;
        public string assetPath;
        public string address;
        public string[] labels;
    }

    [Serializable]
    private sealed class ManifestGroup
    {
        public string name;
        public string bundleMode;
        public int distinctBundleCount;
    }

    [Serializable]
    private sealed class ManifestRoot
    {
        public string localizationSettingsPath;
        public ManifestEntry[] entries;
        public ManifestGroup[] groups;
    }

    [MenuItem("SFM/Apply Addressables Manifest")]
    public static void ApplyManifest()
    {
        var manifestPath = Path.GetFullPath(Path.Combine("Logs", "sfm-addressables-manifest.json"));
        if (!File.Exists(manifestPath))
        {
            Fail($"Manifest not found at {manifestPath}");
            return;
        }

        var manifest = JsonUtility.FromJson<ManifestRoot>(File.ReadAllText(manifestPath));
        if (manifest == null || manifest.entries == null)
        {
            Fail("Failed to parse manifest JSON.");
            return;
        }

        var settings = AddressableAssetSettingsDefaultObject.GetSettings(true);
        if (settings == null)
        {
            Fail("Failed to create/load AddressableAssetSettings.");
            return;
        }

        // Use Asset Database (Fast Mode) in Editor PlayMode so scenes/assets load without a prior Addressables build.
        settings.ActivePlayModeDataBuilderIndex = 0;

        bool requireLoc = !string.IsNullOrEmpty(manifest.localizationSettingsPath);
        bool registeredLoc = TryRegisterLocalizationSettings(manifest.localizationSettingsPath);
        var localeLabelsByCode = LoadProjectLocaleLabels();

        var groupBundleModes = BuildGroupBundleModeMap(manifest.groups, localeLabelsByCode);
        var groups = new Dictionary<string, AddressableAssetGroup>(StringComparer.OrdinalIgnoreCase);
        int added = 0;
        int skipped = 0;
        int labelsApplied = 0;

        foreach (var item in manifest.entries)
        {
            var guid = AssetDatabase.AssetPathToGUID(item.assetPath);
            if (string.IsNullOrEmpty(guid))
            {
                skipped++;
                Debug.LogWarning($"[SfmAddressables] Missing asset GUID for '{item.assetPath}'");
                continue;
            }

            var groupName = CanonicalizeGroupName(item.group, localeLabelsByCode);
            var group = GetOrCreateGroup(settings, groups, groupName);
            var entry = settings.CreateOrMoveEntry(guid, group, group.ReadOnly, false);
            if (entry == null)
            {
                skipped++;
                continue;
            }

            entry.address = item.address;
            if (item.labels != null)
            {
                foreach (var label in item.labels)
                {
                    if (string.IsNullOrEmpty(label)) continue;
                    settings.AddLabel(label, false);
                    entry.SetLabel(label, true, true, false);
                    labelsApplied++;
                }
            }

            added++;
        }

        int packSeparatelyGroups = 0;
        foreach (var kv in groups)
        {
            var g = kv.Value;
            BundledAssetGroupSchema.BundlePackingMode targetMode;
            if (groupBundleModes.TryGetValue(kv.Key, out targetMode))
            {
                var schema = g.GetSchema<BundledAssetGroupSchema>();
                if (schema != null)
                {
                    if (schema.BundleMode != targetMode)
                    {
                        schema.BundleMode = targetMode;
                        EditorUtility.SetDirty(schema);
                    }

                    if (targetMode == BundledAssetGroupSchema.BundlePackingMode.PackSeparately)
                        packSeparatelyGroups++;
                }
            }

            EditorUtility.SetDirty(g);
        }

        EditorUtility.SetDirty(settings);

        AssetDatabase.SaveAssets();
        AssetDatabase.Refresh();
        AddressableAssetGroup lg;
        var localesGroup = groups.TryGetValue("Localization-Locales", out lg) ? lg.entries.Count : -1;
        Debug.Log($"[SfmAddressables] Applied manifest: groups={groups.Count}, packSeparatelyGroups={packSeparatelyGroups}, entriesAdded={added}, skipped={skipped}, labelsApplied={labelsApplied}, localesGroupEntries={localesGroup}, localizationRegistered={registeredLoc}");

        if (SfmBuildTools.IsBatchMode)
            EditorApplication.Exit(skipped > 0 || (requireLoc && !registeredLoc) ? 1 : 0);
    }

    private static bool TryRegisterLocalizationSettings(string localizationSettingsPath)
    {
        if (string.IsNullOrEmpty(localizationSettingsPath))
            return false;

        var locSettings = AssetDatabase.LoadMainAssetAtPath(localizationSettingsPath);
        if (locSettings != null && string.Equals(locSettings.GetType().FullName, LocalizationSettingsTypeName, StringComparison.Ordinal))
        {
            EditorBuildSettings.AddConfigObject("com.unity.localization.settings", locSettings, true);
            return true;
        }

        if (locSettings == null)
            Debug.LogWarning($"[SfmAddressables] LocalizationSettings asset not found at '{localizationSettingsPath}'");
        else
            Debug.LogWarning($"[SfmAddressables] Asset at '{localizationSettingsPath}' loaded as '{locSettings.GetType().FullName}' instead of '{LocalizationSettingsTypeName}' (is com.unity.localization installed?).");
        return false;
    }

    private static Dictionary<string, string> LoadProjectLocaleLabels()
    {
        var labelsByCode = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var guid in AssetDatabase.FindAssets("t:Locale"))
        {
            var path = AssetDatabase.GUIDToAssetPath(guid);
            if (string.IsNullOrEmpty(path))
                continue;

            var localeAsset = AssetDatabase.LoadMainAssetAtPath(path);
            if (localeAsset == null || !string.Equals(localeAsset.GetType().FullName, LocaleTypeName, StringComparison.Ordinal))
                continue;

            using (var so = new SerializedObject(localeAsset))
            {
                var code = so.FindProperty("m_Identifier.m_Code")?.stringValue?.Trim();
                var localeName = so.FindProperty("m_LocaleName")?.stringValue?.Trim();
                if (string.IsNullOrEmpty(localeName))
                    localeName = localeAsset.name?.Trim();
                if (string.IsNullOrEmpty(code) || string.IsNullOrEmpty(localeName))
                    continue;

                var suffix = $"({code})";
                var label = localeName.EndsWith(suffix, StringComparison.OrdinalIgnoreCase)
                    ? localeName
                    : $"{localeName} ({code})";
                if (!labelsByCode.ContainsKey(code))
                    labelsByCode[code] = label;
            }
        }

        return labelsByCode;
    }

    // Canonicalize Localization group names to match Unity.Localization AddressableGroupRules on case-insensitive NTFS.
    private static string CanonicalizeGroupName(string rawName, Dictionary<string, string> localeLabelsByCode)
    {
        if (string.IsNullOrWhiteSpace(rawName))
            return rawName;
        if (string.Equals(rawName, "localization-locales", StringComparison.OrdinalIgnoreCase))
            return "Localization-Locales";
        if (string.Equals(rawName, "localization-assets-shared", StringComparison.OrdinalIgnoreCase))
            return "Localization-Assets-Shared";

        string kind;
        string rest;
        if (rawName.StartsWith("localization-string-tables-", StringComparison.OrdinalIgnoreCase))
        {
            kind = "String";
            rest = rawName.Substring("localization-string-tables-".Length);
        }
        else if (rawName.StartsWith("localization-asset-tables-", StringComparison.OrdinalIgnoreCase))
        {
            kind = "Asset";
            rest = rawName.Substring("localization-asset-tables-".Length);
        }
        else
        {
            return rawName;
        }

        if (!rest.EndsWith(")", StringComparison.Ordinal))
            return rawName;

        var openParen = rest.LastIndexOf('(');
        if (openParen <= 0 || openParen >= rest.Length - 2)
            return rawName;

        var localeCode = rest.Substring(openParen + 1, rest.Length - openParen - 2).Trim();
        string localeLabel;
        if (localeLabelsByCode.TryGetValue(localeCode, out localeLabel))
            return $"Localization-{kind}-Tables-{localeLabel}";

        var rawLocaleName = rest.Substring(0, openParen).Trim();
        var fallbackName = CultureInfo.InvariantCulture.TextInfo.ToTitleCase(rawLocaleName.ToLowerInvariant());
        return $"Localization-{kind}-Tables-{fallbackName} ({localeCode})";
    }

    private static Dictionary<string, BundledAssetGroupSchema.BundlePackingMode> BuildGroupBundleModeMap(
        ManifestGroup[] manifestGroups,
        Dictionary<string, string> localeLabelsByCode)
    {
        var map = new Dictionary<string, BundledAssetGroupSchema.BundlePackingMode>(StringComparer.OrdinalIgnoreCase);
        if (manifestGroups == null)
            return map;

        foreach (var mg in manifestGroups)
        {
            if (mg == null || string.IsNullOrWhiteSpace(mg.name))
                continue;

            var groupName = CanonicalizeGroupName(mg.name, localeLabelsByCode);
            BundledAssetGroupSchema.BundlePackingMode mode;
            if (string.Equals(mg.bundleMode, "PackSeparately", StringComparison.OrdinalIgnoreCase))
                mode = BundledAssetGroupSchema.BundlePackingMode.PackSeparately;
            else if (string.Equals(mg.bundleMode, "PackTogetherByLabel", StringComparison.OrdinalIgnoreCase))
                mode = BundledAssetGroupSchema.BundlePackingMode.PackTogetherByLabel;
            else if (string.Equals(mg.bundleMode, "PackTogether", StringComparison.OrdinalIgnoreCase))
                mode = BundledAssetGroupSchema.BundlePackingMode.PackTogether;
            else if (mg.distinctBundleCount > 1)
                mode = BundledAssetGroupSchema.BundlePackingMode.PackSeparately;
            else
                mode = BundledAssetGroupSchema.BundlePackingMode.PackTogether;

            map[groupName] = mode;
        }

        return map;
    }

    private static AddressableAssetGroup GetOrCreateGroup(
        AddressableAssetSettings settings,
        Dictionary<string, AddressableAssetGroup> cache,
        string groupName)
    {
        AddressableAssetGroup group;
        if (cache.TryGetValue(groupName, out group))
            return group;

        foreach (var existing in settings.groups)
        {
            if (existing != null && string.Equals(existing.Name, groupName, StringComparison.OrdinalIgnoreCase))
            {
                cache[groupName] = existing;
                return existing;
            }
        }

        group = settings.CreateGroup(
            groupName,
            false,
            false,
            false,
            null,
            typeof(ContentUpdateGroupSchema),
            typeof(BundledAssetGroupSchema));
        cache[groupName] = group;
        return group;
    }

    private static void Fail(string message)
    {
        Debug.LogError($"[SfmAddressables] {message}");
        if (SfmBuildTools.IsBatchMode)
            EditorApplication.Exit(1);
    }
}
