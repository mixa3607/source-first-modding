using System.Globalization;
using Sfm.Common.Services;
using Sfm.Tools.Services.Unity.Yaml;
using YamlDotNet.RepresentationModel;

namespace Sfm.Tools.Services.Unity.Project;

internal sealed record SpriteTextureMetaUpdate(
    string TextureMetaPath,
    int Alignment,
    float PivotX,
    float PivotY,
    float BorderLeft,
    float BorderBottom,
    float BorderRight,
    float BorderTop,
    float PixelsToUnits,
    int? Extrude);

internal sealed record SpriteRemapPlan(
    Dictionary<string, string> GuidMap,
    List<string> RemappedFiles,
    List<SpriteTextureMetaUpdate> TextureMetaUpdates);

/// <summary>
/// Builds a safe remap plan for 1:1 tight-trimmed standalone <c>Sprite</c> (<c>ClassID 213</c>)
/// <c>.asset</c> files exported by AssetRipper back to native <c>Texture2D</c> Single-mode sprites.
/// Multi-sprite sheets, <c>SpriteAtlas</c>/packed sprites, polygonal/rigged/secondary-texture sprites,
/// runtime <c>Resources/</c> sprites whose textures live outside the same resource key, and full-rect
/// sprites are left untouched.
/// </summary>
internal sealed class UnitySpriteRemapService
{
    private const int SpriteClassId = 213;
    private const long SpriteSubAssetFileId = 21300000L;
    private const int TextureTypeSprite = 8;
    private const int SpriteModeSingle = 1;
    private const int SpriteModeMultiple = 2;
    private const int SpriteAlignmentCenter = 0;
    private const int SpriteAlignmentCustom = 9;
    private const int SettingsPackedBit = 1 << 0;
    private const int SettingsPackingRotationMask = 0x3C;
    private const int SettingsTightMeshBit = 1 << 6;
    private const float RectEpsilonPx = 0.5f;
    private const float CenterPivotEpsilon = 1e-3f;

    private static readonly HashSet<string> AssetExtensions = new(StringComparer.OrdinalIgnoreCase) { ".asset" };

    public static long NativeSpriteFileId => SpriteSubAssetFileId;

    public SpriteRemapPlan BuildTightSpriteRemapPlan(string assetsDir)
    {
        if (!Directory.Exists(assetsDir))
            return new SpriteRemapPlan(new Dictionary<string, string>(StringComparer.Ordinal), [], []);

        var textureByGuid = IndexTexturesByGuid(assetsDir);
        if (textureByGuid.Count == 0)
            return new SpriteRemapPlan(new Dictionary<string, string>(StringComparer.Ordinal), [], []);

        var spritesByTextureGuid = new Dictionary<string, List<ParsedSpriteAsset>>(StringComparer.Ordinal);
        foreach (var assetPath in FileOps.EnumerateFilesDeterministic(
                     assetsDir, AssetExtensions, skipDotDirs: true, skipBuildDirs: false, skipTildeDirs: true))
        {
            if (!TryParseSpriteAsset(assetPath, out var sprite) || sprite is null)
                continue;

            if (!spritesByTextureGuid.TryGetValue(sprite.TextureGuid, out var list))
            {
                list = [];
                spritesByTextureGuid[sprite.TextureGuid] = list;
            }

            list.Add(sprite);
        }

        var guidMap = new Dictionary<string, string>(StringComparer.Ordinal);
        var remappedFiles = new List<string>();
        var metaUpdates = new List<SpriteTextureMetaUpdate>();

        foreach (var (texGuid, sprites) in spritesByTextureGuid.OrderBy(static kv => kv.Key, StringComparer.Ordinal))
        {
            // Exclude multi-sprite sheets (2+ sprites sharing one Texture2D)
            if (sprites.Count != 1)
                continue;

            var sprite = sprites[0];
            if (!sprite.EligibleForRemap)
                continue;

            if (!textureByGuid.TryGetValue(texGuid, out var texturePath))
                continue;

            var spriteRel = "Assets/" + PathSafety.GetRelativeUnixPath(assetsDir, sprite.AssetPath);
            if (UnityResourcePathRules.TryExtractRuntimeResourceKey(spriteRel, out var spriteResKey))
            {
                var texRel = "Assets/" + PathSafety.GetRelativeUnixPath(assetsDir, texturePath);
                if (!UnityResourcePathRules.TryExtractRuntimeResourceKey(texRel, out var texResKey) ||
                    !string.Equals(spriteResKey, texResKey, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }
            }

            var textureMetaPath = texturePath + ".meta";
            if (!CanUpdateAsSingleSpriteMeta(textureMetaPath))
                continue;

            if (!ImageHeaderReader.TryReadDimensions(texturePath, out var texW, out var texH) || texW <= 0 || texH <= 0)
                continue;

            if (!IsTightTrimmed(sprite, texW, texH))
                continue;

            var fullPivotX = (sprite.RectX + sprite.PivotX * sprite.RectW) / texW;
            var fullPivotY = (sprite.RectY + sprite.PivotY * sprite.RectH) / texH;
            var isCenter = MathF.Abs(fullPivotX - 0.5f) < CenterPivotEpsilon &&
                           MathF.Abs(fullPivotY - 0.5f) < CenterPivotEpsilon;
            var alignment = isCenter ? SpriteAlignmentCenter : SpriteAlignmentCustom;
            if (isCenter)
            {
                fullPivotX = 0.5f;
                fullPivotY = 0.5f;
            }

            var padRight = MathF.Max(0f, texW - (sprite.RectX + sprite.RectW));
            var padTop = MathF.Max(0f, texH - (sprite.RectY + sprite.RectH));
            var fullLeft = sprite.BorderLeft > 0f ? sprite.BorderLeft + sprite.RectX : 0f;
            var fullBottom = sprite.BorderBottom > 0f ? sprite.BorderBottom + sprite.RectY : 0f;
            var fullRight = sprite.BorderRight > 0f ? sprite.BorderRight + padRight : 0f;
            var fullTop = sprite.BorderTop > 0f ? sprite.BorderTop + padTop : 0f;

            guidMap[sprite.SpriteGuid] = texGuid;
            remappedFiles.Add(sprite.AssetPath);
            metaUpdates.Add(new SpriteTextureMetaUpdate(
                textureMetaPath,
                alignment,
                fullPivotX,
                fullPivotY,
                fullLeft,
                fullBottom,
                fullRight,
                fullTop,
                sprite.PixelsToUnits,
                sprite.Extrude));
        }

        return new SpriteRemapPlan(guidMap, remappedFiles, metaUpdates);
    }

    public int ApplyTextureMetaUpdates(IReadOnlyList<SpriteTextureMetaUpdate> updates, bool dryRun)
    {
        var updated = 0;
        foreach (var update in updates)
        {
            if (!UnityYamlFile.TryLoad(update.TextureMetaPath, out var yaml) || yaml is null || yaml.Documents.Count == 0 ||
                !UnityYamlNodes.TryGetMapping(yaml.Documents[0].Root, "TextureImporter", out var importer) ||
                importer is null)
            {
                throw new InvalidDataException(
                    $"Cannot update TextureImporter settings in '{update.TextureMetaPath}' during sprite remap.");
            }

            var doc = yaml.Documents[0];
            var changed = false;
            changed |= SetScalar(importer, "textureType", TextureTypeSprite.ToString(CultureInfo.InvariantCulture));
            changed |= SetScalar(importer, "spriteMode", SpriteModeSingle.ToString(CultureInfo.InvariantCulture));
            changed |= SetScalar(importer, "alignment", update.Alignment.ToString(CultureInfo.InvariantCulture));
            changed |= SetFlowVec(importer, "spritePivot", ("x", FormatFloat(update.PivotX)), ("y", FormatFloat(update.PivotY)));
            changed |= SetFlowVec(
                importer,
                "spriteBorder",
                ("x", FormatFloat(update.BorderLeft)),
                ("y", FormatFloat(update.BorderBottom)),
                ("z", FormatFloat(update.BorderRight)),
                ("w", FormatFloat(update.BorderTop)));
            if (update.PixelsToUnits > 0f)
                changed |= SetScalar(importer, "spritePixelsToUnits", FormatFloat(update.PixelsToUnits));
            if (update.Extrude is { } extrude)
                changed |= SetScalar(importer, "spriteExtrude", extrude.ToString(CultureInfo.InvariantCulture));

            if (!changed)
                continue;

            doc.MarkDirty();
            updated++;
            if (!dryRun)
                UnityProjectFiles.WriteYamlSafely(update.TextureMetaPath, yaml);
        }

        return updated;
    }

    private static bool IsTightTrimmed(ParsedSpriteAsset sprite, int texW, int texH)
    {
        if (sprite.RectW <= 0f || sprite.RectH <= 0f)
            return false;
        if (sprite.RectX < -RectEpsilonPx || sprite.RectY < -RectEpsilonPx)
            return false;
        if (sprite.RectX + sprite.RectW > texW + RectEpsilonPx || sprite.RectY + sprite.RectH > texH + RectEpsilonPx)
            return false;
        if (MathF.Abs(sprite.TextureRectOffsetX) > RectEpsilonPx || MathF.Abs(sprite.TextureRectOffsetY) > RectEpsilonPx)
            return false;

        return sprite.RectX > RectEpsilonPx ||
               sprite.RectY > RectEpsilonPx ||
               sprite.RectW < texW - RectEpsilonPx ||
               sprite.RectH < texH - RectEpsilonPx;
    }

    private static Dictionary<string, string> IndexTexturesByGuid(string assetsDir)
    {
        var map = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var imgPath in FileOps.EnumerateFilesDeterministic(
                     assetsDir, ImageHeaderReader.SupportedExtensions, skipDotDirs: true, skipBuildDirs: false, skipTildeDirs: true))
        {
            if (UnityMetaFileHelper.TryReadGuid(imgPath + ".meta") is { } guid)
                map.TryAdd(guid, imgPath);
        }

        return map;
    }

    private static bool CanUpdateAsSingleSpriteMeta(string metaPath)
    {
        if (!File.Exists(metaPath) ||
            !UnityYamlFile.TryLoad(metaPath, out var yaml) ||
            yaml is null ||
            yaml.Documents.Count == 0 ||
            !UnityYamlNodes.TryGetMapping(yaml.Documents[0].Root, "TextureImporter", out var importer) ||
            importer is null)
        {
            return false;
        }

        if (UnityYamlNodes.TryGetInt(importer, "spriteMode", out var mode) && mode == SpriteModeMultiple)
            return false;

        if (UnityYamlNodes.TryGetMapping(importer, "spriteSheet", out var sheet) &&
            sheet is not null &&
            UnityYamlNodes.TryGetSequence(sheet, "sprites", out var spritesSeq) &&
            spritesSeq is not null &&
            spritesSeq.Children.Count > 0)
        {
            return false;
        }

        return true;
    }

    private static bool TryParseSpriteAsset(string assetPath, out ParsedSpriteAsset? result)
    {
        result = null;
        if (!UnityYamlFile.TryLoad(
                assetPath,
                out var yaml,
                static header => !header.StartsWith("%YAML", StringComparison.Ordinal) ||
                                 !header.Contains("--- !u!213 ", StringComparison.Ordinal)) ||
            yaml is null)
        {
            return false;
        }

        var spriteDoc = yaml.Documents.FirstOrDefault(static d => d.ClassId == SpriteClassId);
        if (spriteDoc is null)
            return false;

        if (UnityMetaFileHelper.TryReadGuid(assetPath + ".meta") is not { } spriteGuid)
            return false;

        if (!UnityYamlNodes.TryGetMapping(spriteDoc.Root, "Sprite", out var spriteMap) || spriteMap is null)
            return false;

        if (!UnityYamlNodes.TryGetMapping(spriteMap, "m_RD", out var rdMap) ||
            rdMap is null ||
            !rdMap.Children.TryGetValue(new YamlScalarNode("texture"), out var texRefNode) ||
            !UnityObjectRef.TryRead(texRefNode, out var texRef) ||
            string.IsNullOrWhiteSpace(texRef.Guid))
        {
            return false;
        }

        var isStandaloneSingleDoc = yaml.Documents.Count == 1 && spriteDoc.FileId == SpriteSubAssetFileId;
        var hasAtlas = HasNonEmptyObjectRef(spriteMap, "m_SpriteAtlas") ||
                       (UnityYamlNodes.TryGetMapping(spriteMap, "m_AtlasRD", out var atlasRdMap) &&
                        atlasRdMap is not null &&
                        HasNonEmptyObjectRef(atlasRdMap, "texture"));
        var hasAlphaTexture = HasNonEmptyObjectRef(rdMap, "alphaTexture");
        var hasSecondaryTextures = UnityYamlNodes.TryGetSequence(rdMap, "secondaryTextures", out var secSeq) &&
                                   secSeq is not null &&
                                   secSeq.Children.Count > 0;
        var hasUnsupportedSettings = UnityYamlNodes.TryGetInt(rdMap, "settingsRaw", out var settingsRaw) &&
                                     ((settingsRaw & SettingsPackedBit) != 0 ||
                                      (settingsRaw & SettingsPackingRotationMask) != 0 ||
                                      (settingsRaw & SettingsTightMeshBit) == 0);
        var hasDownscale = UnityYamlNodes.TryGetFloat(rdMap, "downscaleMultiplier", out var downscale) &&
                           MathF.Abs(downscale - 1f) > 1e-3f;
        var isPolygon = UnityYamlNodes.TryGetInt(spriteMap, "m_IsPolygon", out var polyVal) && polyVal != 0;
        var hasBones = UnityYamlNodes.TryGetSequence(spriteMap, "m_Bones", out var bonesSeq) &&
                       bonesSeq is not null &&
                       bonesSeq.Children.Count > 0;

        var hasRect = TryReadRect(spriteMap, "m_Rect", out var rx, out var ry, out var rw, out var rh);
        var hasPivot = TryReadVec2(spriteMap, "m_Pivot", out var px, out var py);
        var hasBorder = TryReadVec4(spriteMap, "m_Border", out var bl, out var bb, out var br, out var bt);
        var hasOffset = TryReadVec2(rdMap, "textureRectOffset", out var ox, out var oy);
        UnityYamlNodes.TryGetFloat(spriteMap, "m_PixelsToUnits", out var ppu);
        var hasExtrude = UnityYamlNodes.TryGetInt(spriteMap, "m_Extrude", out var extrude);

        var eligible = isStandaloneSingleDoc && !hasAtlas && !hasAlphaTexture && !hasSecondaryTextures &&
                       !hasUnsupportedSettings && !hasDownscale && !isPolygon && !hasBones &&
                       hasRect && hasPivot && hasBorder;

        result = new ParsedSpriteAsset(
            AssetPath: assetPath,
            SpriteGuid: spriteGuid,
            TextureGuid: texRef.Guid,
            EligibleForRemap: eligible,
            RectX: rx,
            RectY: ry,
            RectW: rw,
            RectH: rh,
            PivotX: px,
            PivotY: py,
            BorderLeft: bl,
            BorderBottom: bb,
            BorderRight: br,
            BorderTop: bt,
            TextureRectOffsetX: hasOffset ? ox : 0f,
            TextureRectOffsetY: hasOffset ? oy : 0f,
            PixelsToUnits: ppu > 0f ? ppu : 100f,
            Extrude: hasExtrude && extrude >= 0 ? extrude : null);
        return true;
    }

    private static bool HasNonEmptyObjectRef(YamlMappingNode map, string key) =>
        map.Children.TryGetValue(new YamlScalarNode(key), out var node) &&
        UnityObjectRef.TryRead(node, out var reference) &&
        !string.IsNullOrWhiteSpace(reference.Guid);

    private static bool SetScalar(YamlMappingNode map, string key, string value)
    {
        if (UnityYamlNodes.TryGetScalar(map, key, out var existing) &&
            string.Equals(existing, value, StringComparison.Ordinal))
        {
            return false;
        }

        map.Children[new YamlScalarNode(key)] = new YamlScalarNode(value);
        return true;
    }

    private static bool SetFlowVec(YamlMappingNode map, string key, params (string Key, string Value)[] entries)
    {
        if (UnityYamlNodes.TryGetMapping(map, key, out var existing) && existing is not null &&
            existing.Children.Count == entries.Length &&
            entries.All(e => UnityYamlNodes.TryGetScalar(existing, e.Key, out var cur) &&
                             string.Equals(cur, e.Value, StringComparison.Ordinal)))
        {
            return false;
        }

        map.Children[new YamlScalarNode(key)] = UnityYamlNodes.CreateFlowMapping(entries);
        return true;
    }

    private static bool TryReadRect(YamlMappingNode map, string key, out float x, out float y, out float w, out float h)
    {
        x = y = w = h = 0f;
        return UnityYamlNodes.TryGetMapping(map, key, out var rect) && rect is not null &&
               UnityYamlNodes.TryGetFloat(rect, "x", out x) &&
               UnityYamlNodes.TryGetFloat(rect, "y", out y) &&
               UnityYamlNodes.TryGetFloat(rect, "width", out w) &&
               UnityYamlNodes.TryGetFloat(rect, "height", out h);
    }

    private static bool TryReadVec2(YamlMappingNode map, string key, out float x, out float y)
    {
        x = y = 0f;
        return UnityYamlNodes.TryGetMapping(map, key, out var vec) && vec is not null &&
               UnityYamlNodes.TryGetFloat(vec, "x", out x) &&
               UnityYamlNodes.TryGetFloat(vec, "y", out y);
    }

    private static bool TryReadVec4(YamlMappingNode map, string key, out float x, out float y, out float z, out float w)
    {
        x = y = z = w = 0f;
        return UnityYamlNodes.TryGetMapping(map, key, out var vec) && vec is not null &&
               UnityYamlNodes.TryGetFloat(vec, "x", out x) &&
               UnityYamlNodes.TryGetFloat(vec, "y", out y) &&
               UnityYamlNodes.TryGetFloat(vec, "z", out z) &&
               UnityYamlNodes.TryGetFloat(vec, "w", out w);
    }

    private static string FormatFloat(float value) =>
        MathF.Abs(value) < 1e-6f ? "0" : value.ToString("G7", CultureInfo.InvariantCulture);

    private sealed record ParsedSpriteAsset(
        string AssetPath,
        string SpriteGuid,
        string TextureGuid,
        bool EligibleForRemap,
        float RectX,
        float RectY,
        float RectW,
        float RectH,
        float PivotX,
        float PivotY,
        float BorderLeft,
        float BorderBottom,
        float BorderRight,
        float BorderTop,
        float TextureRectOffsetX,
        float TextureRectOffsetY,
        float PixelsToUnits,
        int? Extrude);
}
