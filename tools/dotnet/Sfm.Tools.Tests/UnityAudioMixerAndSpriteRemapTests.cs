using System.Buffers.Binary;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;
using Sfm.Tools.Commands.Unity;
using Sfm.Tools.Services.Unity.Bootstrap;
using Sfm.Tools.Services.Unity.Project;
using Xunit;

namespace Sfm.Tools.Tests;

public sealed class UnityAudioMixerAndSpriteRemapTests : IDisposable
{
    private readonly string _temp = Path.Combine(Path.GetTempPath(), $"sfm-mixer-sprite-{Guid.NewGuid():N}");

    public void Dispose()
    {
        if (Directory.Exists(_temp))
            Directory.Delete(_temp, recursive: true);
    }

    [Fact]
    public void AudioMixerParamRecovery_RestoresFromCSharpAndIl2CppDbAndHandlesCollisions()
    {
        var projectDir = Path.Combine(_temp, "mixer-proj");
        var srcDir = Path.Combine(_temp, "decompiled-cs");
        var dbPath = Path.Combine(_temp, "il2cpp.sqlite");
        var mixerPath = Path.Combine(projectDir, "Assets", "AudioMixerController", "MasterMixer.mixer");
        Directory.CreateDirectory(Path.GetDirectoryName(mixerPath)!);
        Directory.CreateDirectory(srcDir);

        Assert.Equal(
            UnityAudioMixerParamRecoveryService.ComputeUnityCrc32("MasterVolume"),
            UnityAudioMixerParamRecoveryService.ComputeUnityCrc32("OtWVUHN"));
        Assert.Equal(
            UnityAudioMixerParamRecoveryService.ComputeUnityCrc32("MusicVolume"),
            UnityAudioMixerParamRecoveryService.ComputeUnityCrc32("mposwoH"));

        // "MasterVolume" (from C#) and "MusicVolume" (from il2cpp.sqlite);
        // "Custom_Unreferenced_Param" (human-authored non-placeholder) must stay untouched;
        // "vVWnphN" (unresolved placeholder) stays unresolved.
        File.WriteAllText(mixerPath, """
            %YAML 1.1
            %TAG !u! tag:unity3d.com,2011:
            --- !u!241 &24100000
            AudioMixerController:
              m_Name: MasterMixer
              m_ExposedParameters:
              - guid: 1a4cf62308458588140e5379f0fdaa9e
                name: OtWVUHN
              - guid: aa524ccd01a9f4e1e21c7cd5da851aaf
                name: mposwoH
              - guid: 11111111111111111111111111111111
                name: Custom_Unreferenced_Param
              - guid: cbe4dd6677dcb24acb4d8bbb305cb05e
                name: vVWnphN
            """ + "\n");

        File.WriteAllText(Path.Combine(srcDir, "GameAudio.cs"), """
            public class GameAudio {
                void Apply(UnityEngine.Audio.AudioMixer m) {
                    m.SetFloat("MasterVolume", 0f);
                }
            }
            """);

        using (var conn = new SqliteConnection($"Data Source={dbPath}"))
        {
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "CREATE TABLE strings (id INTEGER PRIMARY KEY, value TEXT NOT NULL); INSERT INTO strings (id, value) VALUES (1, 'MusicVolume');";
            cmd.ExecuteNonQuery();
        }

        var svc = new UnityAudioMixerParamRecoveryService(NullLogger<UnityAudioMixerParamRecoveryService>.Instance);

        var dry = svc.RecoverExposedParameterNames(projectDir, [srcDir], dbPath, dryRun: true);
        Assert.Equal(1, dry.MixersScanned);
        Assert.Equal(1, dry.MixersModified);
        Assert.Equal(2, dry.ParamsRecovered);
        Assert.Equal(1, dry.ParamsAlreadyNamed);
        Assert.Equal(1, dry.ParamsUnresolved);
        Assert.Contains("name: OtWVUHN", File.ReadAllText(mixerPath));

        var applied = svc.RecoverExposedParameterNames(projectDir, [srcDir], dbPath, dryRun: false);
        Assert.Equal(2, applied.ParamsRecovered);
        Assert.Equal(1, applied.ParamsAlreadyNamed);
        Assert.Equal(1, applied.ParamsUnresolved);
        var updated = File.ReadAllText(mixerPath);
        Assert.Contains("name: MasterVolume", updated);
        Assert.Contains("name: MusicVolume", updated);
        Assert.Contains("name: Custom_Unreferenced_Param", updated);
        Assert.Contains("name: vVWnphN", updated);

        // Idempotent on second run.
        var second = svc.RecoverExposedParameterNames(projectDir, [srcDir], dbPath, dryRun: false);
        Assert.Equal(0, second.MixersModified);
        Assert.Equal(0, second.ParamsRecovered);
        Assert.Equal(3, second.ParamsAlreadyNamed);
        Assert.Equal(1, second.ParamsUnresolved);

        // Missing 'strings' table in il2cpp.sqlite degrades cleanly without crashing.
        var ambigDir = Path.Combine(_temp, "mixer-ambig");
        var ambigMixer = Path.Combine(ambigDir, "Assets", "Ambig.mixer");
        Directory.CreateDirectory(Path.GetDirectoryName(ambigMixer)!);
        File.WriteAllText(ambigMixer, """
            %YAML 1.1
            %TAG !u! tag:unity3d.com,2011:
            --- !u!241 &24100000
            AudioMixerController:
              m_ExposedParameters:
              - guid: 1a4cf62308458588140e5379f0fdaa9e
                name: PoLVOrN
            """ + "\n");
        var emptyDbPath = Path.Combine(_temp, "no-strings.sqlite");
        using (var conn = new SqliteConnection($"Data Source={emptyDbPath}"))
        {
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "CREATE TABLE meta (key TEXT PRIMARY KEY, value TEXT);";
            cmd.ExecuteNonQuery();
        }

        var noStringsRes = svc.RecoverExposedParameterNames(ambigDir, [], emptyDbPath, dryRun: false);
        Assert.Equal(1, noStringsRes.MixersScanned);
        Assert.Equal(0, noStringsRes.ParamsRecovered);
        Assert.Equal(1, noStringsRes.ParamsUnresolved);
    }

    [Fact]
    public void SpriteRemap_RewritesTight1To1SpritesTransformsPivotAndBorderAndSkipsUnsafeAssets()
    {
        var projectDir = Path.Combine(_temp, "sprite-proj");
        var assetsDir = Path.Combine(projectDir, "Assets");
        var spriteDir = Path.Combine(assetsDir, "Sprite");
        var texDir = Path.Combine(assetsDir, "Texture2D");
        var prefabDir = Path.Combine(assetsDir, "GameObject");
        Directory.CreateDirectory(spriteDir);
        Directory.CreateDirectory(texDir);
        Directory.CreateDirectory(prefabDir);

        const string arrowTexGuid = "8df51886fa878daece3d60400b3d51f7";
        const string arrowSpriteGuid = "1d015e34e93db9036fc47feb8894a856";
        const string sheetTexGuid = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
        const string sheetSprite1Guid = "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb";
        const string sheetSprite2Guid = "cccccccccccccccccccccccccccccccc";
        const string fullTexGuid = "dddddddddddddddddddddddddddddddd";
        const string fullSpriteGuid = "eeeeeeeeeeeeeeeeeeeeeeeeeeeeeeee";
        const string multiDocTexGuid = "12121212121212121212121212121212";
        const string multiDocSpriteGuid = "34343434343434343434343434343434";
        const string multiModeTexGuid = "56565656565656565656565656565656";
        const string multiModeSpriteGuid = "78787878787878787878787878787878";

        WriteFakePng(Path.Combine(texDir, "menuRightArrow.png"), 64, 64);
        WriteTextureMeta(Path.Combine(texDir, "menuRightArrow.png.meta"), arrowTexGuid);

        // Tight-trimmed 1:1 sprite with 9-slice border & explicit m_Extrude: 0
        WriteSpriteAsset(
            Path.Combine(spriteDir, "menuRightArrow.asset"),
            arrowSpriteGuid,
            arrowTexGuid,
            rectX: 22f, rectY: 6f, rectW: 28f, rectH: 52f,
            pivotX: 10f / 28f, pivotY: 26f / 52f,
            borderL: 4f, borderB: 2f, borderR: 4f, borderT: 2f,
            extrude: 0);

        // Multi-sprite sheet (2 sprites sharing one texture) -> must NOT be remapped
        WriteFakePng(Path.Combine(texDir, "sheet.png"), 128, 128);
        WriteTextureMeta(Path.Combine(texDir, "sheet.png.meta"), sheetTexGuid);
        WriteSpriteAsset(Path.Combine(spriteDir, "sheet_0.asset"), sheetSprite1Guid, sheetTexGuid, 0, 0, 64, 64, 0.5f, 0.5f, 0, 0, 0, 0);
        WriteSpriteAsset(Path.Combine(spriteDir, "sheet_1.asset"), sheetSprite2Guid, sheetTexGuid, 64, 0, 64, 64, 0.5f, 0.5f, 0, 0, 0, 0);

        // Full-rect 1:1 sprite -> must NOT be remapped
        WriteFakePng(Path.Combine(texDir, "full.png"), 64, 64);
        WriteTextureMeta(Path.Combine(texDir, "full.png.meta"), fullTexGuid);
        WriteSpriteAsset(Path.Combine(spriteDir, "full.asset"), fullSpriteGuid, fullTexGuid, 0, 0, 64, 64, 0.5f, 0.5f, 0, 0, 0, 0);

        // Multi-document .asset containing a Sprite -> must NOT be remapped or deleted
        WriteFakePng(Path.Combine(texDir, "multidoc.png"), 64, 64);
        WriteTextureMeta(Path.Combine(texDir, "multidoc.png.meta"), multiDocTexGuid);
        var multiDocPath = Path.Combine(spriteDir, "multidoc.asset");
        WriteSpriteAsset(multiDocPath, multiDocSpriteGuid, multiDocTexGuid, 10, 10, 40, 40, 0.5f, 0.5f, 0, 0, 0, 0);
        File.AppendAllText(multiDocPath, "--- !u!114 &11400000\nMonoBehaviour:\n  m_Name: extra\n");

        // TextureImporter with spriteMode: 2 (Multiple) -> must NOT be overwritten to Single
        WriteFakePng(Path.Combine(texDir, "multimode.png"), 64, 64);
        WriteTextureMeta(Path.Combine(texDir, "multimode.png.meta"), multiModeTexGuid, spriteMode: 2);
        WriteSpriteAsset(Path.Combine(spriteDir, "multimode.asset"), multiModeSpriteGuid, multiModeTexGuid, 10, 10, 40, 40, 0.5f, 0.5f, 0, 0, 0, 0);

        var prefabPath = Path.Combine(prefabDir, "Menu.prefab");
        File.WriteAllText(prefabPath, $$"""
            %YAML 1.1
            %TAG !u! tag:unity3d.com,2011:
            --- !u!114 &11400000
            MonoBehaviour:
              m_Sprite: {fileID: 21300000, guid: {{arrowSpriteGuid}}, type: 2}
              m_SheetSprite: {fileID: 21300000, guid: {{sheetSprite1Guid}}, type: 2}
              m_FullSprite: {fileID: 21300000, guid: {{fullSpriteGuid}}, type: 2}
              m_MultiDocRef: {fileID: 11400000, guid: {{multiDocSpriteGuid}}, type: 2}
              m_MultiModeRef: {fileID: 21300000, guid: {{multiModeSpriteGuid}}, type: 2}
            """ + "\n");

        var rebind = new UnityRebindService(
            new UnityProjectFiles(),
            new UnityScriptIndexer(NullLogger<UnityScriptIndexer>.Instance),
            new UnityAssetIndexer(),
            new UnitySpriteRemapService(),
            NullLogger<UnityRebindService>.Instance);

        var dry = rebind.Rebind(new UnityRebindOptions(
            ProjectDir: projectDir,
            DllMetaPaths: [],
            DllMetaDirs: [],
            ExcludeDlls: [],
            SourceDirs: [],
            UnityDataDir: null,
            RemapShaders: false,
            DummyShaderDirs: [],
            RemapComputes: false,
            DummyComputeDirs: [],
            DryRun: true,
            RemapSprites: true));

        Assert.Equal(1, dry.SpritesIndexed);
        Assert.Equal(1, dry.SpritesRemapped);
        Assert.Equal(1, dry.SpriteTextureMetasUpdated);
        Assert.Equal(1, dry.SpritesRemoved);
        Assert.Equal(0, dry.DummyFilesRemoved);
        Assert.True(File.Exists(Path.Combine(spriteDir, "menuRightArrow.asset")));

        var result = rebind.Rebind(new UnityRebindOptions(
            ProjectDir: projectDir,
            DllMetaPaths: [],
            DllMetaDirs: [],
            ExcludeDlls: [],
            SourceDirs: [],
            UnityDataDir: null,
            RemapShaders: false,
            DummyShaderDirs: [],
            RemapComputes: false,
            DummyComputeDirs: [],
            DryRun: false,
            RemapSprites: true));

        Assert.Equal(1, result.SpritesIndexed);
        Assert.Equal(1, result.SpritesRemapped);
        Assert.Equal(1, result.SpriteTextureMetasUpdated);
        Assert.Equal(1, result.SpritesRemoved);
        Assert.Equal(0, result.DummyFilesRemoved);

        var prefabText = File.ReadAllText(prefabPath);
        Assert.Contains($"guid: {arrowTexGuid}, type: 3", prefabText);
        Assert.DoesNotContain(arrowSpriteGuid, prefabText);
        Assert.Contains($"guid: {sheetSprite1Guid}, type: 2", prefabText);
        Assert.Contains($"guid: {fullSpriteGuid}, type: 2", prefabText);
        Assert.Contains($"guid: {multiDocSpriteGuid}, type: 2", prefabText);
        Assert.Contains($"guid: {multiModeSpriteGuid}, type: 2", prefabText);

        Assert.False(File.Exists(Path.Combine(spriteDir, "menuRightArrow.asset")));
        Assert.False(File.Exists(Path.Combine(spriteDir, "menuRightArrow.asset.meta")));
        Assert.True(File.Exists(Path.Combine(spriteDir, "sheet_0.asset")));
        Assert.True(File.Exists(Path.Combine(spriteDir, "full.asset")));
        Assert.True(File.Exists(multiDocPath));
        Assert.True(File.Exists(Path.Combine(spriteDir, "multimode.asset")));

        var arrowMeta = File.ReadAllText(Path.Combine(texDir, "menuRightArrow.png.meta"));
        Assert.Contains("alignment: 0", arrowMeta);
        Assert.Contains("spritePivot: {x: 0.5, y: 0.5}", arrowMeta);
        Assert.Contains("spriteBorder: {x: 26, y: 8, z: 18, w: 8}", arrowMeta);
        Assert.Contains("spriteExtrude: 0", arrowMeta);

        // Second run is a clean no-op (skips YAML scan when nothing to remap).
        var second = rebind.Rebind(new UnityRebindOptions(
            ProjectDir: projectDir,
            DllMetaPaths: [],
            DllMetaDirs: [],
            ExcludeDlls: [],
            SourceDirs: [],
            UnityDataDir: null,
            RemapShaders: false,
            DummyShaderDirs: [],
            RemapComputes: false,
            DummyComputeDirs: [],
            DryRun: false,
            RemapSprites: true));
        Assert.Equal(0, second.FilesScanned);
        Assert.Equal(0, second.SpritesRemapped);
    }

    [Fact]
    public void SpriteRemap_ProtectsRuntimeResourcesSpritesAndAtlasRdAndFullRectMeshSprites()
    {
        var projectDir = Path.Combine(_temp, "sprite-guard-proj");
        var assetsDir = Path.Combine(projectDir, "Assets");
        var resDir = Path.Combine(assetsDir, "Resources", "Icons");
        var spriteDir = Path.Combine(assetsDir, "Sprite");
        var texDir = Path.Combine(assetsDir, "Texture2D");
        Directory.CreateDirectory(resDir);
        Directory.CreateDirectory(spriteDir);
        Directory.CreateDirectory(texDir);

        const string resTexGuid = "11111111111111111111111111111111";
        const string resSpriteGuid = "22222222222222222222222222222222";
        const string atlasTexGuid = "33333333333333333333333333333333";
        const string atlasSpriteGuid = "44444444444444444444444444444444";
        const string fullRectMeshTexGuid = "66666666666666666666666666666666";
        const string fullRectMeshSpriteGuid = "77777777777777777777777777777777";

        // Tight sprite inside Resources/ whose texture is outside Resources/ must NOT be deleted.
        WriteFakePng(Path.Combine(texDir, "resIcon.png"), 64, 64);
        WriteTextureMeta(Path.Combine(texDir, "resIcon.png.meta"), resTexGuid);
        WriteSpriteAsset(Path.Combine(resDir, "resIcon.asset"), resSpriteGuid, resTexGuid, 10, 10, 40, 40, 0.5f, 0.5f, 0, 0, 0, 0);

        // Tight sprite with packed m_AtlasRD.texture must NOT be remapped.
        WriteFakePng(Path.Combine(texDir, "atlasIcon.png"), 64, 64);
        WriteTextureMeta(Path.Combine(texDir, "atlasIcon.png.meta"), atlasTexGuid);
        WriteSpriteAsset(Path.Combine(spriteDir, "atlasIcon.asset"), atlasSpriteGuid, atlasTexGuid, 10, 10, 40, 40, 0.5f, 0.5f, 0, 0, 0, 0, atlasRdTexGuid: "55555555555555555555555555555555");

        // Sprite with settingsRaw = 0 (FullRect mesh, not Tight) must NOT be remapped.
        WriteFakePng(Path.Combine(texDir, "cropped.png"), 64, 64);
        WriteTextureMeta(Path.Combine(texDir, "cropped.png.meta"), fullRectMeshTexGuid);
        WriteSpriteAsset(Path.Combine(spriteDir, "cropped.asset"), fullRectMeshSpriteGuid, fullRectMeshTexGuid, 10, 10, 40, 40, 0.5f, 0.5f, 0, 0, 0, 0, settingsRaw: 0);

        var plan = new UnitySpriteRemapService().BuildTightSpriteRemapPlan(assetsDir);
        Assert.Empty(plan.GuidMap);
        Assert.Empty(plan.RemappedFiles);
    }

    [Fact]
    public void ImageHeaderReader_ParsesPngBmpTgaJpegAndRejectsCorruptHeaders()
    {
        Directory.CreateDirectory(_temp);

        // BMP (BITMAPINFOHEADER with negative height = top-down)
        var bmpPath = Path.Combine(_temp, "test.bmp");
        var bmp = new byte[26];
        bmp[0] = (byte)'B';
        bmp[1] = (byte)'M';
        BinaryPrimitives.WriteUInt32LittleEndian(bmp.AsSpan(14, 4), 40);
        BinaryPrimitives.WriteInt32LittleEndian(bmp.AsSpan(18, 4), 120);
        BinaryPrimitives.WriteInt32LittleEndian(bmp.AsSpan(22, 4), -80);
        File.WriteAllBytes(bmpPath, bmp);
        Assert.True(ImageHeaderReader.TryReadDimensions(bmpPath, out var bw, out var bh));
        Assert.Equal((120, 80), (bw, bh));

        // Corrupt BMP with int.MinValue height must return false (no OverflowException).
        BinaryPrimitives.WriteInt32LittleEndian(bmp.AsSpan(22, 4), int.MinValue);
        File.WriteAllBytes(bmpPath, bmp);
        Assert.False(ImageHeaderReader.TryReadDimensions(bmpPath, out _, out _));

        // TGA
        var tgaPath = Path.Combine(_temp, "test.tga");
        var tga = new byte[18];
        tga[2] = 2; // uncompressed true-color
        BinaryPrimitives.WriteUInt16LittleEndian(tga.AsSpan(12, 2), 256);
        BinaryPrimitives.WriteUInt16LittleEndian(tga.AsSpan(14, 2), 128);
        File.WriteAllBytes(tgaPath, tga);
        Assert.True(ImageHeaderReader.TryReadDimensions(tgaPath, out var tw, out var th));
        Assert.Equal((256, 128), (tw, th));

        // JPEG with standalone RST0 marker (0xFF 0xD0) before SOF0 (0xFF 0xC0)
        var jpgPath = Path.Combine(_temp, "test.jpg");
        byte[] jpg =
        [
            0xFF, 0xD8, // SOI
            0xFF, 0xD0, // RST0 (standalone, no length)
            0xFF, 0xC0, 0x00, 0x0B, 0x08, 0x01, 0x20, 0x02, 0x40, 0x03, 0x00, 0x00, 0x00, // SOF0: h=288, w=576
        ];
        File.WriteAllBytes(jpgPath, jpg);
        Assert.True(ImageHeaderReader.TryReadDimensions(jpgPath, out var jw, out var jh));
        Assert.Equal((576, 288), (jw, jh));
    }

    private static void WriteFakePng(string path, int width, int height)
    {
        var buf = new byte[24];
        byte[] sig = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];
        sig.CopyTo(buf, 0);
        buf[12] = (byte)'I';
        buf[13] = (byte)'H';
        buf[14] = (byte)'D';
        buf[15] = (byte)'R';
        BinaryPrimitives.WriteInt32BigEndian(buf.AsSpan(16, 4), width);
        BinaryPrimitives.WriteInt32BigEndian(buf.AsSpan(20, 4), height);
        File.WriteAllBytes(path, buf);
    }

    private static void WriteTextureMeta(string path, string guid, int spriteMode = 1)
    {
        File.WriteAllText(path, $$"""
            fileFormatVersion: 2
            guid: {{guid}}
            TextureImporter:
              serializedVersion: 13
              textureType: 8
              spriteMode: {{spriteMode}}
              alignment: 9
              spritePivot: {x: 0.35, y: 0.49}
              spriteBorder: {x: 0, y: 0, z: 0, w: 0}
              spritePixelsToUnits: 100
              spriteExtrude: 1
            """ + "\n");
    }

    private static void WriteSpriteAsset(
        string assetPath,
        string spriteGuid,
        string texGuid,
        float rectX, float rectY, float rectW, float rectH,
        float pivotX, float pivotY,
        float borderL, float borderB, float borderR, float borderT,
        string? atlasRdTexGuid = null,
        int settingsRaw = 64,
        int extrude = 1)
    {
        var atlasRdTex = atlasRdTexGuid is null
            ? "{fileID: 0}"
            : $"{{fileID: 2800000, guid: {atlasRdTexGuid}, type: 3}}";
        File.WriteAllText(assetPath, $$"""
            %YAML 1.1
            %TAG !u! tag:unity3d.com,2011:
            --- !u!213 &21300000
            Sprite:
              m_Name: test
              m_Rect:
                serializedVersion: 2
                x: {{rectX}}
                y: {{rectY}}
                width: {{rectW}}
                height: {{rectH}}
              m_Border: {x: {{borderL}}, y: {{borderB}}, z: {{borderR}}, w: {{borderT}}}
              m_PixelsToUnits: 100
              m_Pivot: {x: {{pivotX}}, y: {{pivotY}}}
              m_Extrude: {{extrude}}
              m_IsPolygon: 0
              m_SpriteAtlas: {fileID: 0}
              m_RD:
                serializedVersion: 3
                texture: {fileID: 2800000, guid: {{texGuid}}, type: 3}
                alphaTexture: {fileID: 0}
                secondaryTextures: []
                textureRectOffset: {x: 0, y: 0}
                settingsRaw: {{settingsRaw}}
                downscaleMultiplier: 1
              m_AtlasRD:
                serializedVersion: 3
                texture: {{atlasRdTex}}
              m_Bones: []
            """ + "\n");
        File.WriteAllText(assetPath + ".meta", $"fileFormatVersion: 2\nguid: {spriteGuid}\n");
    }
}
