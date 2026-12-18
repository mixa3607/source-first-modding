using AssetRipper.Import.AssetCreation;
using AssetRipper.Import.Structure.Assembly.Serializable;
using AssetRipper.Processing;
using AssetRipper.Processing.Editor;
using AssetRipper.SourceGenerated.Classes.ClassID_28;
using AssetRipper.SourceGenerated.Enums;
using Microsoft.Extensions.Logging;

namespace Sfm.AssetRipper.Pipeline.Modifiers;

internal sealed class RgbmLightmapModifier : IRipperPipelineModifier
{
    private const string FieldName = "m_BuildTargetGroupLightmapEncodingQuality";
    private const string StandaloneBuildTarget = "Standalone";
    private const int NormalEncodingQuality = 1;

    private readonly ILogger<RgbmLightmapModifier> _logger;

    public RgbmLightmapModifier(ILogger<RgbmLightmapModifier> logger)
    {
        _logger = logger;
    }

    public string Name => "rgbm-lightmap";

    public bool IsEnabled(RipperPipelineContext context) =>
        !string.IsNullOrWhiteSpace(context.Options.UnityProjectDir);

    public void ConfigureProcessors(List<IAssetProcessor> processors, RipperPipelineContext context) =>
        processors.InsertAfter<EditorFormatProcessor>(new RgbmLightmapProcessor(_logger));

    private sealed class RgbmLightmapProcessor : IAssetProcessor
    {
        private readonly ILogger _logger;

        public RgbmLightmapProcessor(ILogger logger)
        {
            _logger = logger;
        }

        public void Process(GameData gameData)
        {
            var rgbmDetected = gameData.GameBundle
                .FetchAssets()
                .OfType<ITexture2D>()
                .Any(tex => tex.LightmapFormat_C28E == TextureUsageMode.BakedLightmapRGBM);
            if (!rgbmDetected)
                return;

            var patched = false;
            foreach (var playerSettings in gameData.GameBundle.FetchAssets().OfType<TypeTreeObject>())
            {
                if (!playerSettings.IsPlayerSettings)
                    continue;

                var editorFields = playerSettings.EditorFields;
                var fieldIndex = FindFieldIndex(editorFields, FieldName);
                if (fieldIndex < 0 || editorFields.Fields[fieldIndex].AsAssetArray.Length > 0)
                    continue;

                var fieldSpec = editorFields.Type.Fields[fieldIndex];
                var entry = (SerializableStructure)fieldSpec.Type.CreateInstance(
                    editorFields.Depth + 1,
                    gameData.ProjectVersion);

                if (entry.ContainsField("m_BuildTarget"))
                    entry["m_BuildTarget"].AsString = StandaloneBuildTarget;
                if (entry.ContainsField("m_EncodingQuality"))
                    entry["m_EncodingQuality"].AsInt32 = NormalEncodingQuality;

                editorFields.Fields[fieldIndex].AsAssetArray = [entry];
                patched = true;
            }

            if (patched)
            {
                _logger.LogInformation(
                    "Detected RGBM baked lightmaps; set PlayerSettings.{Field} ({Target}={Quality})",
                    FieldName,
                    StandaloneBuildTarget,
                    NormalEncodingQuality);
            }
        }

        private static int FindFieldIndex(SerializableStructure structure, string name)
        {
            for (var i = 0; i < structure.Type.Fields.Count; i++)
            {
                if (string.Equals(structure.Type.Fields[i].Name, name, StringComparison.Ordinal))
                    return i;
            }

            return -1;
        }
    }
}
