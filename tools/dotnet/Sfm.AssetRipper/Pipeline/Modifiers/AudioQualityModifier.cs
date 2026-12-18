using System.Diagnostics.CodeAnalysis;
using AssetRipper.Assets;
using AssetRipper.Export.Configuration;
using AssetRipper.Export.Modules.Audio;
using AssetRipper.Export.UnityProjects;
using AssetRipper.Export.UnityProjects.Audio;
using AssetRipper.Import.Logging;
using AssetRipper.IO.Files;
using AssetRipper.Processing;
using AssetRipper.SourceGenerated.Classes.ClassID_1020;
using AssetRipper.SourceGenerated.Classes.ClassID_83;
using Microsoft.Extensions.Logging;
using RipperLogger = AssetRipper.Import.Logging.Logger;

namespace Sfm.AssetRipper.Pipeline.Modifiers;

internal sealed class AudioQualityModifier : IRipperPipelineModifier
{
    private const float DefaultOggQuality = 0.75f;

    private readonly ILogger<AudioQualityModifier> _logger;
    private int _fixedCount;

    public AudioQualityModifier(ILogger<AudioQualityModifier> logger)
    {
        _logger = logger;
    }

    public string Name => "audio-quality";

    public bool IsEnabled(RipperPipelineContext context) =>
        !string.IsNullOrWhiteSpace(context.Options.UnityProjectDir)
        && AudioClipExporter.IsSupportedExportFormat(context.Settings.ExportSettings.AudioExportFormat);

    public void ConfigureExporters(ProjectExporter projectExporter, RipperPipelineContext context) =>
        projectExporter.OverrideExporter<IAudioClip>(
            new AudioQualityClipExporter(context.Settings.ExportSettings.AudioExportFormat, this));

    public void ConfigurePostExporters(List<IPostExporter> postExporters, RipperPipelineContext context) =>
        postExporters.Add(new AudioQualitySummaryPostExporter(this));

    private void RecordFixedImporter() => Interlocked.Increment(ref _fixedCount);

    private sealed class AudioQualityClipExporter : BinaryAssetExporter
    {
        private readonly AudioExportFormat _audioFormat;
        private readonly AudioQualityModifier _owner;

        public AudioQualityClipExporter(AudioExportFormat audioFormat, AudioQualityModifier owner)
        {
            _audioFormat = audioFormat;
            _owner = owner;
        }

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
                    exportCollection = new AudioQualityClipExportCollection(this, audio, targetExtension, _owner);
                    return true;
                }
            }

            exportCollection = null;
            return false;
        }

        public override bool Export(IExportContainer container, IUnityObjectBase asset, string path, FileSystem fileSystem) =>
            throw new NotSupportedException();
    }

    private sealed class AudioQualityClipExportCollection : AudioExportCollection
    {
        private readonly string _fileExtension;
        private readonly AudioQualityModifier _owner;

        public AudioQualityClipExportCollection(
            AudioQualityClipExporter assetExporter,
            IAudioClip asset,
            string fileExtension,
            AudioQualityModifier owner) : base(assetExporter, asset)
        {
            _fileExtension = fileExtension;
            _owner = owner;
        }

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
                _owner.RecordFixedImporter();
            }

            return importer;
        }

        protected override string GetExportExtension(IUnityObjectBase asset) => _fileExtension;
    }

    private sealed class AudioQualitySummaryPostExporter : IPostExporter
    {
        private readonly AudioQualityModifier _owner;

        public AudioQualitySummaryPostExporter(AudioQualityModifier owner)
        {
            _owner = owner;
        }

        public void DoPostExport(GameData gameData, FullConfiguration settings, FileSystem fileSystem)
        {
            if (_owner._fixedCount > 0)
            {
                _owner._logger.LogInformation(
                    "Set default Vorbis quality to {Quality} on {Count} .ogg AudioImporter(s)",
                    DefaultOggQuality,
                    _owner._fixedCount);
            }
        }
    }
}
