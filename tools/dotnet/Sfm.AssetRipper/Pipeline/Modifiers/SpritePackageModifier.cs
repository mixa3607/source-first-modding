using AssetRipper.Export.Configuration;
using AssetRipper.Export.UnityProjects;
using AssetRipper.Export.UnityProjects.Project;
using AssetRipper.IO.Files;
using AssetRipper.Processing;
using AssetRipper.SourceGenerated.Classes.ClassID_213;
using Microsoft.Extensions.Logging;

namespace Sfm.AssetRipper.Pipeline.Modifiers;

internal sealed class SpritePackageModifier(ILogger<SpritePackageModifier> logger) : IRipperPipelineModifier
{
    private const string SpritePackageName = "com.unity.2d.sprite";
    private const string SpritePackageVersion = "1.0.0";

    private readonly ILogger<SpritePackageModifier> _logger = logger;

    public string Name => "sprite-package";

    public bool IsEnabled(RipperPipelineContext context) =>
        !string.IsNullOrWhiteSpace(context.Options.UnityProjectDir);

    public void ConfigurePostExporters(List<IPostExporter> postExporters, RipperPipelineContext context)
    {
        var idx = postExporters.FindIndex(static p => p is PackageManifestPostExporter);
        if (idx < 0)
            throw new InvalidOperationException($"Pipeline item '{nameof(PackageManifestPostExporter)}' was not found.");
        postExporters[idx] = new SpritePackageManifestPostExporter(_logger);
    }

    private sealed class SpritePackageManifestPostExporter(ILogger logger) : IPostExporter
    {
        private readonly ILogger _logger = logger;

        public void DoPostExport(GameData gameData, FullConfiguration settings, FileSystem fileSystem)
        {
            var manifest = PackageManifest.CreateDefault(settings.Version);
            var hasSprites = gameData.GameBundle.FetchAssets().OfType<ISprite>().Any();
            if (hasSprites && manifest.Dependencies.TryAdd(SpritePackageName, SpritePackageVersion))
            {
                _logger.LogInformation(
                    "Added {Package}@{Version} to Packages/manifest.json",
                    SpritePackageName,
                    SpritePackageVersion);
            }

            var packagesDirectory = fileSystem.Path.Join(settings.ProjectRootPath, "Packages");
            fileSystem.Directory.Create(packagesDirectory);
            var path = fileSystem.Path.Join(packagesDirectory, "manifest.json");
            using var stream = fileSystem.File.Create(path);
            manifest.Save(stream);
        }
    }
}
