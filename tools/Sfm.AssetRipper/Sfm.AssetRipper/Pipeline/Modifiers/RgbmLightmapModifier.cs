using AssetRipper.Import.AssetCreation;
using AssetRipper.Import.Structure.Assembly.Serializable;
using AssetRipper.Processing;
using AssetRipper.Processing.Editor;
using AssetRipper.SourceGenerated.Classes.ClassID_28;
using AssetRipper.SourceGenerated.Enums;

namespace Sfm.AssetRipper.Pipeline.Modifiers;

internal sealed class RgbmLightmapModifier : IRipperPipelineModifier
{
    private const string DetectedMetricKey = "rgbmLightmapDetected";
    private const string PatchedMetricKey = "rgbmLightmapPatched";
    private const string FieldName = "m_BuildTargetGroupLightmapEncodingQuality";
    private const string StandaloneBuildTarget = "Standalone";
    private const int NormalEncodingQuality = 1;

    public string Name => "rgbm-lightmap";

    public void ConfigureProcessors(List<IAssetProcessor> processors, RipperPipelineContext context) =>
        processors.InsertAfter<EditorFormatProcessor>(new RgbmLightmapProcessor(context));

    private sealed class RgbmLightmapProcessor(RipperPipelineContext context) : IAssetProcessor
    {
        private readonly RipperPipelineContext _context = context;

        public void Process(GameData gameData)
        {
            var rgbmDetected = gameData.GameBundle
                .FetchAssets()
                .OfType<ITexture2D>()
                .Any(tex => tex.LightmapFormat_C28E == TextureUsageMode.BakedLightmapRGBM);

            _context.SetMetric(DetectedMetricKey, rgbmDetected);
            if (!rgbmDetected)
            {
                _context.SetMetric(PatchedMetricKey, false);
                return;
            }

            var patched = false;
            foreach (var playerSettings in gameData.GameBundle.FetchAssets().OfType<TypeTreeObject>())
            {
                if (!playerSettings.IsPlayerSettings)
                    continue;

                var editorFields = playerSettings.EditorFields;
                var fieldIndex = FindFieldIndex(editorFields, FieldName);
                if (fieldIndex < 0)
                    continue;

                if (editorFields.Fields[fieldIndex].AsAssetArray.Length > 0)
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

            _context.SetMetric(PatchedMetricKey, patched);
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
