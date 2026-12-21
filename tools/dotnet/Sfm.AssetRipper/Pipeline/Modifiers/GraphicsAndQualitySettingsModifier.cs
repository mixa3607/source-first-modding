using AssetRipper.Processing;
using AssetRipper.Processing.Editor;
using AssetRipper.SourceGenerated.Classes.ClassID_30;
using AssetRipper.SourceGenerated.Classes.ClassID_47;
using AssetRipper.SourceGenerated.Classes.ClassID_48;
using AssetRipper.SourceGenerated.NativeEnums.Global;
using Microsoft.Extensions.Logging;

namespace Sfm.AssetRipper.Pipeline.Modifiers;

/// <summary>
/// Fixes post-conversion <see cref="IGraphicsSettings"/> and <see cref="IQualitySettings"/>
/// defaults emitted by <see cref="EditorFormatProcessor"/>: preserves GPU instancing variants
/// when shaders use <c>INSTANCING_ON</c>, deduplicates <c>m_AlwaysIncludedShaders</c>, and
/// clamps out-of-range <c>m_PerPlatformDefaultQuality</c> indices to the exported quality tiers.
/// </summary>
internal sealed class GraphicsAndQualitySettingsModifier(ILogger<GraphicsAndQualitySettingsModifier> logger)
    : IRipperPipelineModifier
{
    private const string InstancingKeyword = "INSTANCING_ON";

    private readonly ILogger<GraphicsAndQualitySettingsModifier> _logger = logger;

    public string Name => "graphics-quality-settings";

    public bool IsEnabled(RipperPipelineContext context) =>
        !string.IsNullOrWhiteSpace(context.Options.UnityProjectDir);

    public void ConfigureProcessors(List<IAssetProcessor> processors, RipperPipelineContext context)
    {
        var idx = processors.FindIndex(static p => p is EditorFormatProcessor);
        if (idx < 0)
            throw new InvalidOperationException($"Pipeline anchor '{nameof(EditorFormatProcessor)}' was not found.");
        processors.Insert(idx + 1, new GraphicsAndQualitySettingsProcessor(_logger));
    }

    private sealed class GraphicsAndQualitySettingsProcessor(ILogger logger) : IAssetProcessor
    {
        private readonly ILogger _logger = logger;

        public void Process(GameData gameData)
        {
            var hasInstancingShaders = gameData.GameBundle
                .FetchAssets()
                .OfType<IShader>()
                .Any(UsesInstancingKeyword);

            foreach (var asset in gameData.GameBundle.FetchAssets())
            {
                switch (asset)
                {
                    case IGraphicsSettings graphicsSettings:
                        FixGraphicsSettings(graphicsSettings, hasInstancingShaders);
                        break;
                    case IQualitySettings qualitySettings:
                        FixQualitySettings(qualitySettings);
                        break;
                }
            }
        }

        private void FixGraphicsSettings(IGraphicsSettings settings, bool hasInstancingShaders)
        {
            if (hasInstancingShaders
                && settings.Has_InstancingStripping()
                && settings.InstancingStripping == (int)InstancingStrippingMode.StripUnused)
            {
                settings.InstancingStripping = (int)InstancingStrippingMode.KeepAll;
                _logger.LogInformation(
                    "Detected {Keyword} shaders; set GraphicsSettings.m_InstancingStripping={Mode}",
                    InstancingKeyword,
                    (int)InstancingStrippingMode.KeepAll);
            }

            if (settings.Has_AlwaysIncludedShaders() && settings.AlwaysIncludedShaders.Count > 1)
            {
                var seen = new HashSet<(int FileID, long PathID)>();
                var removed = 0;
                for (var i = 0; i < settings.AlwaysIncludedShaders.Count;)
                {
                    var pptr = settings.AlwaysIncludedShaders[i];
                    if (pptr.PathID != 0 && !seen.Add((pptr.FileID, pptr.PathID)))
                    {
                        settings.AlwaysIncludedShaders.RemoveAt(i);
                        removed++;
                    }
                    else
                    {
                        i++;
                    }
                }

                if (removed > 0)
                {
                    _logger.LogInformation(
                        "Removed {Count} duplicate entry/entries from GraphicsSettings.m_AlwaysIncludedShaders",
                        removed);
                }
            }
        }

        private void FixQualitySettings(IQualitySettings settings)
        {
            var tierCount = settings.QualitySettings.Count;
            if (tierCount <= 0)
                return;

            var maxIndex = tierCount - 1;
            var clamped = 0;

            if (settings.CurrentQuality < 0 || settings.CurrentQuality > maxIndex)
            {
                settings.CurrentQuality = Math.Clamp(settings.CurrentQuality, 0, maxIndex);
                clamped++;
            }

            var perPlatform = settings.PerPlatformDefaultQuality;
            for (var i = 0; i < perPlatform.Count; i++)
            {
                var pair = perPlatform.GetPair(i);
                if (pair.Value < 0 || pair.Value > maxIndex)
                {
                    pair.Value = Math.Clamp(pair.Value, 0, maxIndex);
                    clamped++;
                }
            }

            if (clamped > 0)
            {
                _logger.LogInformation(
                    "Clamped {Count} out-of-range quality index/indices in QualitySettings to [0, {MaxIndex}] ({TierCount} tier(s))",
                    clamped,
                    maxIndex,
                    tierCount);
            }
        }

        private static bool UsesInstancingKeyword(IShader shader)
        {
            if (!shader.Has_ParsedForm())
                return false;

            var form = shader.ParsedForm;
            if (form.Has_KeywordNames())
            {
                foreach (var kw in form.KeywordNames)
                {
                    if (string.Equals(kw.String, InstancingKeyword, StringComparison.Ordinal))
                        return true;
                }
            }

            foreach (var subShader in form.SubShaders)
            {
                foreach (var pass in subShader.Passes)
                {
                    for (var i = 0; i < pass.NameIndices.Count; i++)
                    {
                        if (string.Equals(pass.NameIndices.GetPair(i).Key.String, InstancingKeyword, StringComparison.Ordinal))
                            return true;
                    }
                }
            }

            return false;
        }
    }
}
