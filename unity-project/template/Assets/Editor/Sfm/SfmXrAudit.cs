using System;
using System.Collections;
using System.Linq;
using System.Reflection;
using UnityEditor;
using UnityEngine;

public static class SfmXrAudit
{
    private const string XrManagementConfigKey = "com.unity.xr.management.loader_settings";
    private const string DefaultOpenXrConfigKey = "com.unity.xr.openxr.settings4";

    public static int AuditXrSettings() => ValidateXrBuildSettings(logAsWarning: false);

    internal static int ValidateXrBuildSettings(bool logAsWarning, BuildTargetGroup? targetGroupOverride = null)
    {
        var perBuildTargetAssets = SfmProjectAudit.FindAssetPathsByType("XRGeneralSettingsPerBuildTarget");
        var generalSettingsAssets = SfmProjectAudit.FindAssetPathsByType("XRGeneralSettings");
        var openXrSettingsAssets = SfmProjectAudit.FindAssetPathsByType("OpenXRSettings");
        var openXrPackageSettingsAssets = SfmProjectAudit.FindAssetPathsByType("OpenXRPackageSettings");

        if (perBuildTargetAssets.Count == 0
            && generalSettingsAssets.Count == 0
            && openXrSettingsAssets.Count == 0
            && openXrPackageSettingsAssets.Count == 0)
        {
            return 0;
        }

        var targetGroup = targetGroupOverride.HasValue && targetGroupOverride.Value != BuildTargetGroup.Unknown
            ? targetGroupOverride.Value
            : ResolveBuildTargetGroup();
        var openXrConfigKey = ResolveOpenXrConfigKey();
        var prefix = logAsWarning ? "[SfmBuildHooks] WARN" : "[SfmAudit] ERROR";
        int issues = 0;
        Action<string> reportIssue = message =>
        {
            issues++;
            if (logAsWarning)
                Debug.LogWarning($"{prefix} {message}");
            else
                Debug.LogError($"{prefix} {message}");
        };

        if (perBuildTargetAssets.Count > 0 || generalSettingsAssets.Count > 0)
        {
            var foundAssets = perBuildTargetAssets.Count > 0 ? perBuildTargetAssets : generalSettingsAssets;
            UnityEngine.Object loaderConfig;
            if (!SfmProjectAudit.TryGetEditorBuildConfigObject(XrManagementConfigKey, out loaderConfig) || loaderConfig == null)
            {
                reportIssue($"Found XRManagement settings asset(s) ({string.Join(", ", foundAssets)}) but EditorBuildSettings is missing '{XrManagementConfigKey}'.");
            }
            else
            {
                var configPath = AssetDatabase.GetAssetPath(loaderConfig);
                var targetSettings = InvokeMethod(loaderConfig, "SettingsForBuildTarget", targetGroup);
                if (targetSettings == null)
                {
                    reportIssue($"XRManagement config '{configPath}' has no {targetGroup} XRGeneralSettings entry.");
                }
                else
                {
                    var manager = GetPropertyOrFieldValue(targetSettings, "Manager")
                        ?? GetPropertyOrFieldValue(targetSettings, "AssignedSettings")
                        ?? GetPropertyOrFieldValue(targetSettings, "m_LoaderManagerInstance");
                    if (IsUnityNull(manager))
                    {
                        reportIssue($"XRManagement config '{configPath}' has null {targetGroup} XRManagerSettings (may have been wiped by XRGeneralSettingsUpgrade).");
                    }
                    else
                    {
                        var activeLoaders = CountNonNullEnumerableItems(
                            GetPropertyOrFieldValue(manager, "activeLoaders")
                            ?? GetPropertyOrFieldValue(manager, "m_Loaders"));
                        if (activeLoaders < 1)
                        {
                            reportIssue($"XRManagement config '{configPath}' has 0 active {targetGroup} XR loaders (expected >= 1).");
                        }
                    }
                }
            }
        }

        if (openXrSettingsAssets.Count > 0 || openXrPackageSettingsAssets.Count > 0)
        {
            var foundAssets = openXrSettingsAssets.Count > 0 ? openXrSettingsAssets : openXrPackageSettingsAssets;
            UnityEngine.Object openXrConfig;
            if (!SfmProjectAudit.TryGetEditorBuildConfigObject(openXrConfigKey, out openXrConfig) || openXrConfig == null)
            {
                reportIssue($"Found OpenXR settings asset(s) ({string.Join(", ", foundAssets)}) but EditorBuildSettings is missing '{openXrConfigKey}'.");
            }
            else
            {
                var configPath = AssetDatabase.GetAssetPath(openXrConfig);
                var targetOpenXr = InvokeMethod(openXrConfig, "GetSettingsForBuildTargetGroup", targetGroup);
                if (IsUnityNull(targetOpenXr))
                {
                    reportIssue($"OpenXR config '{configPath}' has null {targetGroup} OpenXRSettings.");
                }
            }
        }

        if (!logAsWarning)
        {
            Debug.Log($"[SfmAudit] XRSettings checked ({targetGroup}): perBuildTarget={perBuildTargetAssets.Count}, generalSettings={generalSettingsAssets.Count}, openXr={openXrSettingsAssets.Count}, errors={issues}");
        }

        return issues;
    }

    internal static bool IsStereoInstancingActive()
    {
        if (PlayerSettings.stereoRenderingPath == StereoRenderingPath.Instancing)
            return true;

        var targetGroup = ResolveBuildTargetGroup();
        var openXrConfigKey = ResolveOpenXrConfigKey();
        UnityEngine.Object openXrConfig;
        if (SfmProjectAudit.TryGetEditorBuildConfigObject(openXrConfigKey, out openXrConfig) && openXrConfig != null)
        {
            var targetSettings = InvokeMethod(openXrConfig, "GetSettingsForBuildTargetGroup", targetGroup);
            var renderMode = GetPropertyOrFieldValue(targetSettings, "renderMode");
            return renderMode != null
                && string.Equals(renderMode.ToString(), "SinglePassInstanced", StringComparison.Ordinal);
        }

        foreach (var path in SfmProjectAudit.FindAssetPathsByType("OpenXRSettings"))
        {
            var asset = AssetDatabase.LoadMainAssetAtPath(path);
            var renderMode = GetPropertyOrFieldValue(asset, "renderMode");
            if (renderMode != null && string.Equals(renderMode.ToString(), "SinglePassInstanced", StringComparison.Ordinal))
                return true;
        }

        return false;
    }

    internal static BuildTarget ResolveBuildTarget()
    {
        var active = EditorUserBuildSettings.activeBuildTarget;
        return active == BuildTarget.NoTarget ? BuildTarget.StandaloneWindows64 : active;
    }

    internal static BuildTargetGroup ResolveBuildTargetGroup()
    {
        var group = BuildPipeline.GetBuildTargetGroup(ResolveBuildTarget());
        return group == BuildTargetGroup.Unknown ? BuildTargetGroup.Standalone : group;
    }

    private static string ResolveOpenXrConfigKey()
    {
        var candidateTypes = new[]
        {
            "UnityEngine.XR.OpenXR.Constants",
            "UnityEngine.XR.OpenXR.OpenXRSettings",
            "UnityEditor.XR.OpenXR.OpenXRPackageSettings",
        };

        const BindingFlags flags = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
        foreach (var assembly in AppDomain.CurrentDomain.GetAssemblies())
        {
            foreach (var typeName in candidateTypes)
            {
                Type type;
                try
                {
                    type = assembly.GetType(typeName, throwOnError: false);
                }
                catch
                {
                    continue;
                }
                if (type == null) continue;

                var field = type.GetField("k_SettingsKey", flags) ?? type.GetField("SettingsKey", flags);
                if (field != null && field.FieldType == typeof(string))
                {
                    var value = field.GetValue(null) as string;
                    if (!string.IsNullOrEmpty(value))
                        return value;
                }

                var prop = type.GetProperty("k_SettingsKey", flags) ?? type.GetProperty("SettingsKey", flags);
                if (prop != null && prop.PropertyType == typeof(string) && prop.GetIndexParameters().Length == 0)
                {
                    var value = prop.GetValue(null, null) as string;
                    if (!string.IsNullOrEmpty(value))
                        return value;
                }
            }
        }

        return DefaultOpenXrConfigKey;
    }

    private static object InvokeMethod(object instance, string methodName, params object[] args)
    {
        if (IsUnityNull(instance)) return null;
        try
        {
            var argTypes = args.Select(a => a?.GetType() ?? typeof(object)).ToArray();
            var method = instance.GetType().GetMethod(
                methodName,
                BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic,
                null,
                argTypes,
                null);
            return method?.Invoke(instance, args);
        }
        catch
        {
            return null;
        }
    }

    private static object GetPropertyOrFieldValue(object instance, string memberName)
    {
        if (IsUnityNull(instance)) return null;
        const BindingFlags flags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
        var type = instance.GetType();
        try
        {
            var prop = type.GetProperty(memberName, flags);
            if (prop != null && prop.GetIndexParameters().Length == 0)
                return prop.GetValue(instance, null);

            var field = type.GetField(memberName, flags);
            if (field != null)
                return field.GetValue(instance);
        }
        catch
        {
            // Ignore reflection access errors.
        }
        return null;
    }

    private static bool IsUnityNull(object obj) =>
        obj == null || (obj is UnityEngine.Object && ((UnityEngine.Object)obj) == null);

    private static int CountNonNullEnumerableItems(object maybeEnumerable)
    {
        var enumerable = maybeEnumerable as IEnumerable;
        if (enumerable == null)
            return 0;

        int count = 0;
        foreach (var item in enumerable)
        {
            if (!IsUnityNull(item))
                count++;
        }
        return count;
    }
}
