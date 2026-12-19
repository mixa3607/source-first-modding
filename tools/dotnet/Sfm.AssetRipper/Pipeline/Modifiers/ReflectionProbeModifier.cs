using AssetRipper.Processing;
using AssetRipper.SourceGenerated.Classes.ClassID_215;
using AssetRipper.SourceGenerated.Enums;
using Microsoft.Extensions.Logging;

namespace Sfm.AssetRipper.Pipeline.Modifiers;

/// <summary>
/// Converts unbaked <c>Baked</c> <see cref="IReflectionProbe"/> components
/// (where <c>m_BakedTexture</c> is null) to <c>Realtime</c> /
/// <see cref="ReflectionProbeRefreshMode.OnAwake"/> at export time so scenes render reflections
/// cleanly in both Editor PlayMode and Player builds without an <c>IProcessSceneWithReport</c> hook.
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

        private readonly ILogger _logger = logger;

        public void Process(GameData gameData)
        {
            var fixedCount = 0;

            foreach (var probe in gameData.GameBundle.FetchAssets().OfType<IReflectionProbe>())
            {
                if (probe.Mode != ReflectionProbeModeBaked || probe.BakedTextureP is not null)
                    continue;

                probe.Mode = ReflectionProbeModeRealtime;
                probe.RefreshModeE = ReflectionProbeRefreshMode.OnAwake;
                probe.TimeSlicingModeE = ReflectionProbeTimeSlicingMode.NoTimeSlicing;
                fixedCount++;
            }

            if (fixedCount > 0)
            {
                _logger.LogInformation(
                    "Converted {Count} unbaked Baked ReflectionProbe component(s) to Realtime/OnAwake",
                    fixedCount);
            }
        }
    }
}
