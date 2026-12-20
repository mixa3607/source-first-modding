using AssetRipper.Assets.Collections;
using AssetRipper.Export.UnityProjects;
using AssetRipper.IO.Files;
using AssetRipper.Primitives;
using AssetRipper.Processing.AudioMixers;
using AssetRipper.SourceGenerated.Classes.ClassID_213;
using AssetRipper.SourceGenerated.Classes.ClassID_240;
using AssetRipper.SourceGenerated.Classes.ClassID_687078895;
using AssetRipper.SourceGenerated.Extensions;
using Microsoft.Extensions.Logging;

namespace Sfm.AssetRipper.Pipeline.Modifiers.Guids;

/// <summary>
/// Wires deterministic Unity GUID / SpriteID generation hooks for scenes, sprites,
/// audio mixers, and exported asset collections during AssetRipper export.
/// </summary>
internal sealed class DeterministicGuidModifier(ILogger<DeterministicGuidModifier> logger) : IRipperPipelineModifier
{
    private readonly ILogger<DeterministicGuidModifier> _logger = logger;
    private readonly Dictionary<string, int> _spriteNameCounters = new(StringComparer.Ordinal);
    private readonly Dictionary<string, UnityGuid> _assignedSceneGuids = new(StringComparer.Ordinal);
    private readonly HashSet<UnityGuid> _claimedGuids = [];
    private GuidBaseline? _baseline;
    private AddressablesGuidMap? _addressables;
    private int _sceneGuidCount;
    private int _sceneBaselineCount;
    private int _sceneAddressablesCount;
    private int _spriteIdCount;
    private int _spriteBaselineCount;
    private int _audioMixerGuidCount;

    public string Name => "deterministic-guids";

    public bool IsEnabled(RipperPipelineContext context) =>
        !string.IsNullOrWhiteSpace(context.Options.UnityProjectDir);

    public void OnExportStarting(RipperPipelineContext context)
    {
        _baseline = !string.IsNullOrWhiteSpace(context.Options.GuidBaselineDir)
            ? GuidBaseline.Load(context.Options.GuidBaselineDir, _logger, _claimedGuids)
            : null;
        _addressables = context.Addressables;

        SceneDefinition.CustomGuidGenerator = GenerateSceneGuid;
        AudioMixerProcessor.CustomGuidGenerator = GenerateAudioMixerGuid;
        SpriteMetaDataExtensions.CustomSpriteIdGenerator = GenerateSpriteId;
    }

    public void ConfigureExporters(ProjectExporter projectExporter, RipperPipelineContext context) =>
        projectExporter.EventCollectionsCreated += OnCollectionsCreated;

    public void OnExportFinished()
    {
        if (_spriteIdCount > 0)
        {
            _logger.LogInformation(
                "Assigned deterministic SpriteID to {Sprites} sprite(s) ({Baseline} from baseline)",
                _spriteIdCount,
                _spriteBaselineCount);
        }

        SceneDefinition.CustomGuidGenerator = null;
        AudioMixerProcessor.CustomGuidGenerator = null;
        SpriteMetaDataExtensions.CustomSpriteIdGenerator = null;
        _baseline = null;
        _addressables = null;
        _spriteNameCounters.Clear();
        _assignedSceneGuids.Clear();
        _claimedGuids.Clear();
    }

    private void OnCollectionsCreated(List<IExportCollection> collections)
    {
        var stats = CollectionGuidAssigner.Assign(collections, _baseline, _addressables, _claimedGuids);

        _logger.LogInformation(
            "Assigned deterministic GUIDs to {Total} asset(s) ({Unique} unique, {Colliding} in {Groups} collision group(s), {Baseline} from baseline, {Addressables} from Addressables); scenes={Scenes} (baseline={SceneBaseline}, addressables={SceneAddressables}), audioMixer={AudioMixer}",
            stats.TotalAssets,
            stats.UniqueAssets,
            stats.CollidingAssets,
            stats.CollisionGroups,
            stats.BaselineMatches,
            stats.AddressablesMatches,
            _sceneGuidCount,
            _sceneBaselineCount,
            _sceneAddressablesCount,
            _audioMixerGuidCount);
    }

    private UnityGuid GenerateSceneGuid(string scenePath)
    {
        var normalizedPath = CollectionGuidAssigner.NormalizePath(scenePath);
        var relUnityPath = normalizedPath.EndsWith(".unity", StringComparison.Ordinal)
            ? normalizedPath
            : $"{normalizedPath}.unity";
        _sceneGuidCount++;

        if (_assignedSceneGuids.TryGetValue(relUnityPath, out var alreadyAssigned))
            return alreadyAssigned;

        if (_baseline is not null && _baseline.TryClaimExactPath(relUnityPath, out var baselineGuid))
        {
            _sceneBaselineCount++;
            _assignedSceneGuids[relUnityPath] = baselineGuid;
            return baselineGuid;
        }

        if (_addressables is not null && _addressables.TryClaimScene(relUnityPath, _claimedGuids, out var aaGuid))
        {
            _sceneAddressablesCount++;
            _assignedSceneGuids[relUnityPath] = aaGuid;
            return aaGuid;
        }

        var allocated = CollectionGuidAssigner.AllocateUnique(
            UnityGuid.Md5Hash($"sfm:scene:v1|{normalizedPath}"),
            normalizedPath,
            _claimedGuids);
        _assignedSceneGuids[relUnityPath] = allocated;
        return allocated;
    }

    private UnityGuid GenerateAudioMixerGuid(IAudioMixer mixer, string subKey)
    {
        _audioMixerGuidCount++;
        var mixerKey = CollectionGuidAssigner.BuildPrimaryKey(mixer);
        return UnityGuid.Md5Hash($"sfm:audiomixer:v1|{mixerKey}|{subKey}");
    }

    private string GenerateSpriteId(ISprite sprite, ISpriteAtlas? atlas)
    {
        _spriteIdCount++;
        var texture = sprite.TryGetTexture();
        var textureKey = texture is not null ? CollectionGuidAssigner.BuildPrimaryKey(texture) : "no-texture";
        var spriteName = sprite.Name.String;

        if (_baseline is not null && texture is not null)
        {
            var textureDir = CollectionGuidAssigner.NormalizePath(FileSystem.FixInvalidPathCharacters(texture.GetBestDirectory()));
            var textureStem = CollectionGuidAssigner.NormalizeSanitizedFileName(texture).ToLowerInvariant();
            foreach (var ext in GuidBaseline.TextureExtensions)
            {
                var relPath = $"{textureDir}/{textureStem}.{ext}";
                if (_baseline.TryGetSpriteId(relPath, spriteName, out var baselineId))
                {
                    _spriteBaselineCount++;
                    return baselineId;
                }
            }
        }

        var counterKey = $"{textureKey}|{spriteName}";
        _spriteNameCounters.TryGetValue(counterKey, out var occurrence);
        _spriteNameCounters[counterKey] = occurrence + 1;

        var raw = occurrence == 0
            ? $"sfm:sprite:v1|{textureKey}|{spriteName}"
            : $"sfm:sprite:v1|{textureKey}|{spriteName}#{occurrence}";
        return UnityGuid.Md5Hash(raw).ToString();
    }
}
