using AssetRipper.Export.Configuration;
using AssetRipper.Export.UnityProjects;
using AssetRipper.Export.UnityProjects.Project;
using AssetRipper.IO.Files;
using AssetRipper.Processing;
using AssetRipper.SourceGenerated.Classes.ClassID_213;

namespace Sfm.AssetRipper.Pipeline.Modifiers;

internal sealed class SpritePackageModifier : IRipperPipelineModifier
{
    private const string SpritePackageName = "com.unity.2d.sprite";
    private const string SpritePackageVersion = "1.0.0";
    private const string MetricKey = "spritePackageAdded";

    public string Name => "sprite-package";

    public void ConfigurePostExporters(List<IPostExporter> postExporters, RipperPipelineContext context) =>
        postExporters.Replace<PackageManifestPostExporter>(new SpritePackageManifestPostExporter(context));

    private sealed class SpritePackageManifestPostExporter(RipperPipelineContext context) : IPostExporter
    {
        private readonly RipperPipelineContext _context = context;

        public void DoPostExport(GameData gameData, FullConfiguration settings, FileSystem fileSystem)
        {
            var manifest = PackageManifest.CreateDefault(settings.Version);
            var hasSprites = gameData.GameBundle.FetchAssets().OfType<ISprite>().Any();
            var added = hasSprites && manifest.Dependencies.TryAdd(SpritePackageName, SpritePackageVersion);
            _context.SetMetric(MetricKey, added);

            var packagesDirectory = fileSystem.Path.Join(settings.ProjectRootPath, "Packages");
            fileSystem.Directory.Create(packagesDirectory);
            var path = fileSystem.Path.Join(packagesDirectory, "manifest.json");
            using var stream = fileSystem.File.Create(path);
            manifest.Save(stream);
        }
    }
}
