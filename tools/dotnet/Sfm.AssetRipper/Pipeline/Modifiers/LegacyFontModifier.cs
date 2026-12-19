using AssetRipper.Processing;
using AssetRipper.SourceGenerated.Classes.ClassID_128;
using AssetRipper.SourceGenerated.Enums;
using Microsoft.Extensions.Logging;

namespace Sfm.AssetRipper.Pipeline.Modifiers;

/// <summary>
/// Clears dangling runtime-generated atlas references (<c>m_Texture</c> / <c>m_DefaultMaterial</c>)
/// on dynamic system <see cref="IFont"/> assets (<c>m_FontData</c> empty, <c>m_FontNames</c> non-empty)
/// so Unity re-renders them dynamically instead of reporting missing font textures.
/// </summary>
internal sealed class LegacyFontModifier(ILogger<LegacyFontModifier> logger) : IRipperPipelineModifier
{
    private readonly ILogger<LegacyFontModifier> _logger = logger;

    public string Name => "legacy-fonts";

    public bool IsEnabled(RipperPipelineContext context) =>
        !string.IsNullOrWhiteSpace(context.Options.UnityProjectDir);

    public void ConfigureProcessors(List<IAssetProcessor> processors, RipperPipelineContext context)
    {
        var idx = processors.FindIndex(static p => p is MainAssetProcessor);
        if (idx < 0)
            throw new InvalidOperationException($"Pipeline anchor '{nameof(MainAssetProcessor)}' was not found.");
        processors.Insert(idx, new LegacyFontProcessor(_logger));
    }

    private sealed class LegacyFontProcessor(ILogger logger) : IAssetProcessor
    {
        private readonly ILogger _logger = logger;

        public void Process(GameData gameData)
        {
            var fixedCount = 0;

            foreach (var font in gameData.GameBundle.FetchAssets().OfType<IFont>())
            {
                if (font.FontData.Length > 0 ||
                    font.FontNames.Count == 0 ||
                    font.CharacterRects.Count > 0 ||
                    font.ConvertCase != (int)FontTextureCase.Dynamic)
                {
                    continue;
                }

                var changed = false;
                if (font.Texture.FileID != 0 || font.Texture.PathID != 0)
                {
                    font.TextureP = null;
                    changed = true;
                }

                if (font.DefaultMaterial.FileID != 0 || font.DefaultMaterial.PathID != 0)
                {
                    font.DefaultMaterialP = null;
                    changed = true;
                }

                if (changed)
                    fixedCount++;
            }

            if (fixedCount > 0)
            {
                _logger.LogInformation(
                    "Cleared dangling runtime atlas references on {Count} dynamic system Font asset(s)",
                    fixedCount);
            }
        }
    }
}
