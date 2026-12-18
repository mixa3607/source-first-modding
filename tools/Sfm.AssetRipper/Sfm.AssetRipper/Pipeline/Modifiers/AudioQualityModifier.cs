using System.Diagnostics.CodeAnalysis;
using AssetRipper.Assets;
using AssetRipper.Export.Configuration;
using AssetRipper.Export.Modules.Audio;
using AssetRipper.Export.UnityProjects;
using AssetRipper.Export.UnityProjects.Audio;
using AssetRipper.Import.Logging;
using AssetRipper.IO.Files;
using AssetRipper.SourceGenerated.Classes.ClassID_1020;
using AssetRipper.SourceGenerated.Classes.ClassID_83;
using RipperLogger = AssetRipper.Import.Logging.Logger;

namespace Sfm.AssetRipper.Pipeline.Modifiers;

internal sealed class AudioQualityModifier : IRipperPipelineModifier
{
    private const float DefaultOggQuality = 0.75f;
    private const string MetricKey = "oggMetasQualityFixed";

    public string Name => "audio-quality";

    public bool IsEnabled(RipperPipelineContext context) =>
        AudioClipExporter.IsSupportedExportFormat(context.Settings.ExportSettings.AudioExportFormat);

    public void ConfigureExporters(ProjectExporter projectExporter, RipperPipelineContext context)
    {
        context.SetMetric(MetricKey, 0);
        projectExporter.OverrideExporter<IAudioClip>(new AudioQualityClipExporter(context));
    }

    private sealed class AudioQualityClipExporter(RipperPipelineContext context) : BinaryAssetExporter
    {
        private readonly RipperPipelineContext _context = context;
        private readonly AudioExportFormat _audioFormat = context.Settings.ExportSettings.AudioExportFormat;

        public override bool TryCreateCollection(
            IUnityObjectBase asset,
            [NotNullWhen(true)] out IExportCollection? exportCollection)
        {
            if (asset is IAudioClip audio)
            {
                if (!AudioClipDecoder.TryDecode(audio, out var decodedData, out var fileExtension, out var message))
                {
                    RipperLogger.Warning(LogCategory.Export, message);
                }
                else if (decodedData.Length == 0)
                {
                    RipperLogger.Warning(LogCategory.Export, $"Decoded audio data is empty for '{audio.Name}'");
                }
                else
                {
                    var targetExtension = _audioFormat == AudioExportFormat.PreferWav && fileExtension == "ogg"
                        ? "wav"
                        : fileExtension;
                    exportCollection = new AudioQualityClipExportCollection(this, audio, targetExtension, _context);
                    return true;
                }
            }

            exportCollection = null;
            return false;
        }

        public override bool Export(IExportContainer container, IUnityObjectBase asset, string path, FileSystem fileSystem) =>
            throw new NotSupportedException();
    }

    private sealed class AudioQualityClipExportCollection(
        AudioQualityClipExporter assetExporter,
        IAudioClip asset,
        string fileExtension,
        RipperPipelineContext context) : AudioExportCollection(assetExporter, asset)
    {
        private readonly string _fileExtension = fileExtension;
        private readonly RipperPipelineContext _context = context;

        protected override bool ExportInner(IExportContainer container, string filePath, string dirPath, FileSystem fileSystem)
        {
            if (!AudioClipDecoder.TryDecode(Asset, out var data, out var decodedExtension, out var message))
            {
                RipperLogger.Error(LogCategory.Export, message);
                return false;
            }

            if (decodedExtension is "ogg" && _fileExtension is "wav")
                data = AudioConverter.OggToWav(data);

            fileSystem.File.WriteAllBytes(filePath, data);
            return true;
        }

        protected override IAudioImporter CreateImporter(IExportContainer container)
        {
            var importer = base.CreateImporter(container);
            if (_fileExtension.Equals("ogg", StringComparison.OrdinalIgnoreCase) &&
                importer.Has_DefaultSettings() &&
                importer.DefaultSettings.Quality == 0f)
            {
                importer.DefaultSettings.Quality = DefaultOggQuality;
                _context.IncrementCounter(MetricKey);
            }

            return importer;
        }

        protected override string GetExportExtension(IUnityObjectBase asset) => _fileExtension;
    }
}
