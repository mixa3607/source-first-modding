using AssetRipper.Export.Configuration;
using AssetRipper.Export.UnityProjects;
using AssetRipper.IO.Files;
using AssetRipper.Primitives;
using AssetRipper.Processing;
using Microsoft.Extensions.Logging;

namespace Sfm.AssetRipper.Pipeline.Modifiers;

/// <summary>
/// Writes <c>ProjectSettings/URPProjectSettings.asset</c> when the game includes URP
/// (<c>Unity.RenderPipelines.Universal.Runtime</c>), preventing Unity from running
/// destructive automatic material upgrades on first Editor open.
/// </summary>
internal sealed class UrpProjectSettingsModifier(ILogger<UrpProjectSettingsModifier> logger) : IRipperPipelineModifier
{
    private const string UrpAssemblyName = "Unity.RenderPipelines.Universal.Runtime";

    private readonly ILogger<UrpProjectSettingsModifier> _logger = logger;

    public string Name => "urp-project-settings";

    public bool IsEnabled(RipperPipelineContext context) =>
        !string.IsNullOrWhiteSpace(context.Options.UnityProjectDir);

    public void ConfigurePostExporters(List<IPostExporter> postExporters, RipperPipelineContext context) =>
        postExporters.Add(new UrpProjectSettingsPostExporter(_logger));

    private sealed class UrpProjectSettingsPostExporter(ILogger logger) : IPostExporter
    {
        private readonly ILogger _logger = logger;

        public void DoPostExport(GameData gameData, FullConfiguration settings, FileSystem fileSystem)
        {
            var hasUrp = gameData.AssemblyManager.GetAssemblies()
                .Any(a => string.Equals(a.Name, UrpAssemblyName, StringComparison.OrdinalIgnoreCase));
            if (!hasUrp)
                return;

            var projectSettingsDir = fileSystem.Path.Join(settings.ProjectRootPath, "ProjectSettings");
            var targetPath = fileSystem.Path.Join(projectSettingsDir, "URPProjectSettings.asset");
            if (fileSystem.File.Exists(targetPath))
                return;

            var materialVersion = ResolveMaterialVersion(settings.Version);
            fileSystem.Directory.Create(projectSettingsDir);
            fileSystem.File.WriteAllText(targetPath, $$"""
                %YAML 1.1
                %TAG !u! tag:unity3d.com,2011:
                --- !u!114 &1
                MonoBehaviour:
                  m_ObjectHideFlags: 61
                  m_CorrespondingSourceObject: {fileID: 0}
                  m_PrefabInstance: {fileID: 0}
                  m_PrefabAsset: {fileID: 0}
                  m_GameObject: {fileID: 0}
                  m_Enabled: 1
                  m_EditorHideFlags: 0
                  m_Script: {fileID: 11500000, guid: 247994e1f5a72c2419c26a37e9334c01, type: 3}
                  m_Name: 
                  m_EditorClassIdentifier: 
                  m_LastMaterialVersion: {{materialVersion}}
                """ + "\n");

            _logger.LogInformation(
                "Detected URP ({Assembly}); wrote ProjectSettings/URPProjectSettings.asset (m_LastMaterialVersion={Version})",
                UrpAssemblyName,
                materialVersion);
        }

        private static int ResolveMaterialVersion(UnityVersion version) =>
            version.Major switch
            {
                >= 6000 => 10,
                >= 2022 => 8,
                2021 => 6,
                2020 => 4,
                _ => 2,
            };
    }
}
