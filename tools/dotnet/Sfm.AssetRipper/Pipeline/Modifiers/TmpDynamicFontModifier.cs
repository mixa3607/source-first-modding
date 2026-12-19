using AssetRipper.Import.Structure.Assembly.Serializable;
using AssetRipper.Processing;
using AssetRipper.SourceGenerated.Classes.ClassID_114;
using AssetRipper.SourceGenerated.Classes.ClassID_28;
using AssetRipper.SourceGenerated.Enums;
using AssetRipper.SourceGenerated.Extensions;
using Microsoft.Extensions.Logging;

namespace Sfm.AssetRipper.Pipeline.Modifiers;

/// <summary>
/// Populates cleared 0x0 <see cref="ITexture2D"/> atlas textures referenced by dynamic
/// <c>TMP_FontAsset</c> MonoBehaviours (<c>m_AtlasPopulationMode == 1</c>) with blank
/// <see cref="TextureFormat.Alpha8"/> buffers of size <c>m_AtlasWidth x m_AtlasHeight</c>.
/// Preserves the original texture GUID so both the font asset and every secondary material preset
/// resolve cleanly by exact <c>PPtr</c> without name-prefix heuristics.
/// </summary>
internal sealed class TmpDynamicFontModifier(ILogger<TmpDynamicFontModifier> logger) : IRipperPipelineModifier
{
    private const int DynamicAtlasPopulationMode = 1;
    private const int DefaultAtlasSize = 1024;

    private readonly ILogger<TmpDynamicFontModifier> _logger = logger;

    public string Name => "tmp-dynamic-fonts";

    public bool IsEnabled(RipperPipelineContext context) =>
        !string.IsNullOrWhiteSpace(context.Options.UnityProjectDir);

    public void ConfigureProcessors(List<IAssetProcessor> processors, RipperPipelineContext context)
    {
        var idx = processors.FindIndex(static p => p is MainAssetProcessor);
        if (idx < 0)
            throw new InvalidOperationException($"Pipeline anchor '{nameof(MainAssetProcessor)}' was not found.");
        processors.Insert(idx, new TmpDynamicFontProcessor(_logger));
    }

    private sealed class TmpDynamicFontProcessor(ILogger logger) : IAssetProcessor
    {
        private readonly ILogger _logger = logger;

        public void Process(GameData gameData)
        {
            var fixedTextures = new HashSet<ITexture2D>();

            foreach (var mb in gameData.GameBundle.FetchAssets().OfType<IMonoBehaviour>())
            {
                if (mb.ScriptP is not { } script ||
                    !string.Equals(script.ClassName_R, "TMP_FontAsset", StringComparison.Ordinal))
                {
                    continue;
                }

                if (mb.Structure is not SerializableStructure structure)
                    continue;

                if (!structure.ContainsField("m_AtlasPopulationMode") ||
                    structure["m_AtlasPopulationMode"].AsInt32 != DynamicAtlasPopulationMode)
                {
                    continue;
                }

                var width = structure.ContainsField("m_AtlasWidth") && structure["m_AtlasWidth"].AsInt32 > 0
                    ? structure["m_AtlasWidth"].AsInt32
                    : DefaultAtlasSize;
                var height = structure.ContainsField("m_AtlasHeight") && structure["m_AtlasHeight"].AsInt32 > 0
                    ? structure["m_AtlasHeight"].AsInt32
                    : DefaultAtlasSize;

                foreach (var (fieldName, pptr) in structure.FetchDependencies())
                {
                    if (!fieldName.Contains("Atlas", StringComparison.OrdinalIgnoreCase))
                        continue;

                    if (mb.Collection.TryGetAsset(pptr) is not ITexture2D tex)
                        continue;

                    if (tex.Width_C28 > 0 && tex.Height_C28 > 0)
                        continue;

                    if (!fixedTextures.Add(tex))
                        continue;

                    var byteCount = width * height;
                    tex.Width_C28 = width;
                    tex.Height_C28 = height;
                    tex.Format_C28E = TextureFormat.Alpha8;
                    tex.MipCount_C28 = 1;
                    tex.IsReadable_C28 = true;
                    tex.CompleteImageSize_C28_Int32 = byteCount;
                    tex.CompleteImageSize_C28_UInt32 = (uint)byteCount;
                    tex.ImageData_C28 = new byte[byteCount];
                    tex.StreamData_C28?.ClearValues();
                }
            }

            if (fixedTextures.Count > 0)
            {
                _logger.LogInformation(
                    "Populated {Count} cleared 0x0 dynamic TMP_FontAsset atlas texture(s) with Alpha8 placeholders",
                    fixedTextures.Count);
            }
        }
    }
}
