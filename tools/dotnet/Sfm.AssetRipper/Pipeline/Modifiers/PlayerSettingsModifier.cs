using System.Globalization;
using AssetRipper.Assets;
using AssetRipper.Assets.Metadata;
using AssetRipper.Import.AssetCreation;
using AssetRipper.Import.Structure.Assembly.Serializable;
using AssetRipper.Primitives;
using AssetRipper.Processing;
using AssetRipper.Processing.Editor;
using AssetRipper.SourceGenerated.Classes.ClassID_141;
using Microsoft.Extensions.Logging;

namespace Sfm.AssetRipper.Pipeline.Modifiers;

/// <summary>
/// Restores standalone Windows <c>PlayerSettings</c> fields on <see cref="TypeTreeObject"/>
/// (<c>ClassID 129</c>) directly in <c>EditorFields</c> right after <see cref="EditorFormatProcessor"/>:
/// graphics API list and dynamic batching from <see cref="IBuildSettings"/>, graphics jobs / job mode /
/// incremental GC from <c>boot.config</c>, and strips dangling null (<c>PathID == 0</c>) entries from
/// <c>preloadedAssets</c>.
/// </summary>
internal sealed class PlayerSettingsModifier(ILogger<PlayerSettingsModifier> logger) : IRipperPipelineModifier
{
    private const string TargetPlatformKey = "WindowsStandaloneSupport";
    private const string BatchingTargetKey = "Standalone";

    private readonly ILogger<PlayerSettingsModifier> _logger = logger;

    public string Name => "player-settings";

    public bool IsEnabled(RipperPipelineContext context) =>
        !string.IsNullOrWhiteSpace(context.Options.UnityProjectDir);

    public void ConfigureProcessors(List<IAssetProcessor> processors, RipperPipelineContext context)
    {
        var idx = processors.FindIndex(static p => p is EditorFormatProcessor);
        if (idx < 0)
            throw new InvalidOperationException($"Pipeline anchor '{nameof(EditorFormatProcessor)}' was not found.");
        processors.Insert(idx + 1, new PlayerSettingsProcessor(context.Options.Inputs, _logger));
    }

    private sealed class PlayerSettingsProcessor(
        IReadOnlyList<string> inputPaths,
        ILogger logger) : IAssetProcessor
    {
        private readonly IReadOnlyList<string> _inputPaths = inputPaths;
        private readonly ILogger _logger = logger;

        public void Process(GameData gameData)
        {
            var buildSettings = gameData.GameBundle.FetchAssets().OfType<IBuildSettings>().FirstOrDefault();
            int[]? graphicsApis = buildSettings is not null && buildSettings.Has_GraphicsAPIs() && buildSettings.GraphicsAPIs.Count > 0
                ? [.. buildSettings.GraphicsAPIs]
                : null;
            bool? enableDynamicBatching = buildSettings is not null && buildSettings.Has_EnableDynamicBatching()
                ? buildSettings.EnableDynamicBatching
                : null;

            var bootConfig = TryFindAndParseBootConfig(_inputPaths);

            foreach (var playerSettings in gameData.GameBundle.FetchAssets().OfType<TypeTreeObject>())
            {
                if (!playerSettings.IsPlayerSettings)
                    continue;

                var editorFields = playerSettings.EditorFields;
                var changes = new List<string>();

                if (enableDynamicBatching is { } dynBatch &&
                    TryPopulateEmptyEntry(editorFields, "m_BuildTargetBatching", gameData.ProjectVersion, entry =>
                    {
                        SetString(entry, "m_BuildTarget", BatchingTargetKey);
                        // Unity defaults static batching to enabled on Standalone builds.
                        SetBool(entry, "m_StaticBatching", true);
                        SetBool(entry, "m_DynamicBatching", dynBatch);
                    }))
                {
                    changes.Add($"m_BuildTargetBatching(dynamic={(dynBatch ? 1 : 0)})");
                }

                if (bootConfig?.EnableGraphicsJobs is { } gfxJobs &&
                    TryPopulateEmptyEntry(editorFields, "m_BuildTargetGraphicsJobs", gameData.ProjectVersion, entry =>
                    {
                        SetString(entry, "m_BuildTarget", TargetPlatformKey);
                        SetBool(entry, "m_GraphicsJobs", gfxJobs);
                    }))
                {
                    changes.Add($"m_BuildTargetGraphicsJobs={(gfxJobs ? 1 : 0)}");
                }

                if (bootConfig?.NativeGraphicsJobs is { } nativeJobs &&
                    TryPopulateEmptyEntry(editorFields, "m_BuildTargetGraphicsJobMode", gameData.ProjectVersion, entry =>
                    {
                        // Unity GraphicsJobMode: 0 = Native, 1 = Legacy
                        SetString(entry, "m_BuildTarget", TargetPlatformKey);
                        SetInt32(entry, "m_GraphicsJobMode", nativeJobs ? 0 : 1);
                    }))
                {
                    changes.Add($"m_BuildTargetGraphicsJobMode={(nativeJobs ? 0 : 1)}");
                }

                if (graphicsApis is { Length: > 0 } apis &&
                    TryPopulateEmptyEntry(editorFields, "m_BuildTargetGraphicsAPIs", gameData.ProjectVersion, entry =>
                    {
                        SetString(entry, "m_BuildTarget", TargetPlatformKey);
                        if (entry.ContainsField("m_APIs"))
                            entry["m_APIs"].AsInt32Array = apis;
                        SetBool(entry, "m_Automatic", false);
                    }))
                {
                    changes.Add($"m_BuildTargetGraphicsAPIs=[{string.Join(',', apis)}]");
                }

                if (bootConfig?.IncrementalGc is { } incGc &&
                    editorFields.TryGetIndex("gcIncremental", out var gcIdx) &&
                    editorFields.Fields[gcIdx].AsBoolean != incGc)
                {
                    editorFields.Fields[gcIdx].AsBoolean = incGc;
                    changes.Add($"gcIncremental={(incGc ? 1 : 0)}");
                }

                var strippedNulls = StripNullPreloadedAssets(editorFields);
                if (strippedNulls > 0)
                    changes.Add($"preloadedAssets(-{strippedNulls} null)");

                if (changes.Count > 0)
                {
                    _logger.LogInformation(
                        "Updated PlayerSettings EditorFields ({Changes})",
                        string.Join(", ", changes));
                }
            }
        }
    }

    private sealed record BootConfigValues(
        bool? EnableGraphicsJobs,
        bool? NativeGraphicsJobs,
        bool? IncrementalGc);

    private static bool TryPopulateEmptyEntry(
        SerializableStructure editorFields,
        string fieldName,
        UnityVersion version,
        Action<SerializableStructure> populate)
    {
        if (!editorFields.TryGetIndex(fieldName, out var fieldIndex) ||
            editorFields.Fields[fieldIndex].AsAssetArray.Length > 0)
        {
            return false;
        }

        var fieldSpec = editorFields.Type.Fields[fieldIndex];
        var entry = (SerializableStructure)fieldSpec.Type.CreateInstance(editorFields.Depth + 1, version);
        populate(entry);
        editorFields.Fields[fieldIndex].AsAssetArray = [entry];
        return true;
    }

    private static int StripNullPreloadedAssets(SerializableStructure editorFields)
    {
        if (!editorFields.TryGetIndex("preloadedAssets", out var idx))
            return 0;

        var items = editorFields.Fields[idx].AsAssetArray;
        if (items.Length == 0)
            return 0;

        var kept = new List<IUnityAssetBase>(items.Length);
        var removed = 0;
        foreach (var item in items)
        {
            if (IsNullPointer(item))
                removed++;
            else
                kept.Add(item);
        }

        if (removed > 0)
            editorFields.Fields[idx].AsAssetArray = [.. kept];

        return removed;
    }

    private static bool IsNullPointer(IUnityAssetBase item) =>
        item switch
        {
            IPPtr pptr => pptr.PathID == 0,
            SerializableStructure s when s.ContainsField("m_PathID") => s["m_PathID"].AsInt64 == 0,
            _ => false,
        };

    private static void SetString(SerializableStructure entry, string field, string value)
    {
        if (entry.ContainsField(field))
            entry[field].AsString = value;
    }

    private static void SetBool(SerializableStructure entry, string field, bool value)
    {
        if (entry.ContainsField(field))
            entry[field].AsBoolean = value;
    }

    private static void SetInt32(SerializableStructure entry, string field, int value)
    {
        if (entry.ContainsField(field))
            entry[field].AsInt32 = value;
    }

    private static BootConfigValues? TryFindAndParseBootConfig(IReadOnlyList<string> inputPaths)
    {
        var bootConfigPath = FindBootConfigPath(inputPaths);
        return bootConfigPath is null ? null : ParseBootConfigLines(File.ReadLines(bootConfigPath));
    }

    private static BootConfigValues ParseBootConfigLines(IEnumerable<string> lines)
    {
        bool? enableGfxJobs = null;
        bool? nativeGfxJobs = null;
        bool? incrementalGc = null;

        foreach (var rawLine in lines)
        {
            var line = rawLine.Trim();
            if (line.Length == 0 || line.StartsWith('#'))
                continue;

            var eq = line.IndexOf('=');
            if (eq <= 0)
                continue;

            var key = line[..eq].Trim();
            var value = line[(eq + 1)..].Trim();

            if (key.Equals("gfx-enable-gfx-jobs", StringComparison.OrdinalIgnoreCase) &&
                TryParseBoolInt(value, out var gfxJobs))
            {
                enableGfxJobs = gfxJobs;
            }
            else if (key.Equals("gfx-enable-native-gfx-jobs", StringComparison.OrdinalIgnoreCase) &&
                     TryParseBoolInt(value, out var nativeJobs))
            {
                nativeGfxJobs = nativeJobs;
            }
            else if (key.Equals("gc-max-time-slice", StringComparison.OrdinalIgnoreCase) &&
                     int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var slice))
            {
                incrementalGc = slice > 0;
            }
        }

        return new BootConfigValues(enableGfxJobs, nativeGfxJobs, incrementalGc);
    }

    private static string? FindBootConfigPath(IReadOnlyList<string> inputPaths)
    {
        foreach (var raw in inputPaths)
        {
            if (string.IsNullOrWhiteSpace(raw))
                continue;

            var full = Path.GetFullPath(raw);
            if (File.Exists(full))
            {
                var dir = Path.GetDirectoryName(full);
                if (dir is null)
                    continue;

                var sibling = Path.Combine(dir, "boot.config");
                if (File.Exists(sibling))
                    return sibling;

                var exeDataDir = Path.Combine(dir, Path.GetFileNameWithoutExtension(full) + "_Data");
                var exeDataBoot = Path.Combine(exeDataDir, "boot.config");
                if (File.Exists(exeDataBoot))
                    return exeDataBoot;

                if (FindInDataSubdirs(dir) is { } nestedFromFile)
                    return nestedFromFile;
                continue;
            }

            if (!Directory.Exists(full))
                continue;

            var direct = Path.Combine(full, "boot.config");
            if (File.Exists(direct))
                return direct;

            if (FindInDataSubdirs(full) is { } nestedFromDir)
                return nestedFromDir;
        }

        return null;
    }

    private static string? FindInDataSubdirs(string parentDir)
    {
        foreach (var subDir in Directory.EnumerateDirectories(parentDir, "*", SearchOption.TopDirectoryOnly)
                     .OrderBy(static d => d, StringComparer.OrdinalIgnoreCase))
        {
            var name = Path.GetFileName(subDir);
            if (!name.EndsWith("_Data", StringComparison.OrdinalIgnoreCase))
                continue;

            var nested = Path.Combine(subDir, "boot.config");
            if (File.Exists(nested))
                return nested;
        }

        return null;
    }

    private static bool TryParseBoolInt(string value, out bool result)
    {
        if (value == "1" || value.Equals("true", StringComparison.OrdinalIgnoreCase))
        {
            result = true;
            return true;
        }

        if (value == "0" || value.Equals("false", StringComparison.OrdinalIgnoreCase))
        {
            result = false;
            return true;
        }

        result = false;
        return false;
    }
}
