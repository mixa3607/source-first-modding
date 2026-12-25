using AssetRipper.Processing;
using AssetRipper.SourceGenerated.Classes.ClassID_215;
using AssetRipper.SourceGenerated.Enums;
using Microsoft.Extensions.Logging;

namespace Sfm.AssetRipper.Pipeline.Modifiers;

/// <summary>
/// Preserves baked cubemaps on <c>Baked</c> <see cref="IReflectionProbe"/> components by converting
/// them to <c>Custom</c> mode with <c>m_CustomBakedTexture</c> (since <c>m_BakedTexture</c> is
/// Release-only and omitted from Editor YAML), and converts unbaked <c>Baked</c> probes (where
/// <c>m_BakedTexture</c> is null) to <c>Realtime</c> /
/// <see cref="ReflectionProbeRefreshMode.OnAwake"/>.
/// </summary>
internal sealed class ReflectionProbeModifier(ILogger<ReflectionProbeModifier> logger) : IRipperPipelineModifier
{
    private readonly ILogger<ReflectionProbeModifier> _logger = logger;

    public string Name => "reflection-probes";

    public bool IsEnabled(RipperPipelineContext context) =>
        !string.IsNullOrWhiteSpace(context.Options.UnityProjectDir);

    public void ConfigureProcessors(List<IAssetProcessor> processors, RipperPipelineContext context)
    {
        var idx = processors.FindIndex(static p => p is MainAssetProcessor);
        if (idx < 0)
            throw new InvalidOperationException($"Pipeline anchor '{nameof(MainAssetProcessor)}' was not found.");
        processors.Insert(idx, new ReflectionProbeProcessor(_logger));
    }

    private sealed class ReflectionProbeProcessor(ILogger logger) : IAssetProcessor
    {
        private const int ReflectionProbeModeBaked = 0;
        private const int ReflectionProbeModeRealtime = 1;
        private const int ReflectionProbeModeCustom = 2;

        private readonly ILogger _logger = logger;

        public void Process(GameData gameData)
        {
            var preservedBakedCount = 0;
            var convertedRealtimeCount = 0;

            foreach (var probe in gameData.GameBundle.FetchAssets().OfType<IReflectionProbe>())
            {
                if (probe.Mode != ReflectionProbeModeBaked)
                    continue;

                if (probe.BakedTextureP is { } bakedTexture)
                {
                    probe.Mode = ReflectionProbeModeCustom;
                    probe.CustomBakedTextureP = bakedTexture;
                    probe.BakedTextureP = null;
                    preservedBakedCount++;
                }
                else
                {
                    probe.Mode = ReflectionProbeModeRealtime;
                    probe.RefreshModeE = ReflectionProbeRefreshMode.OnAwake;
                    probe.TimeSlicingModeE = ReflectionProbeTimeSlicingMode.NoTimeSlicing;
                    convertedRealtimeCount++;
                }
            }

            if (preservedBakedCount > 0)
            {
                _logger.LogInformation(
                    "Preserved baked cubemaps on {Count} Baked ReflectionProbe component(s) via Custom mode",
                    preservedBakedCount);
            }

            if (convertedRealtimeCount > 0)
            {
                _logger.LogInformation(
                    "Converted {Count} unbaked Baked ReflectionProbe component(s) to Realtime/OnAwake",
                    convertedRealtimeCount);
            }
        }
    }
}
