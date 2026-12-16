using System.Text;
using Sfm.Tools.Services.Unity.Yaml;
using Xunit;
using YamlDotNet.RepresentationModel;

namespace Sfm.Tools.Tests;

public sealed class UnityYamlServiceTests : IDisposable
{
    private readonly string _temp = Directory.CreateTempSubdirectory("sfm-unity-yaml-").FullName;

    public void Dispose()
    {
        if (Directory.Exists(_temp))
            Directory.Delete(_temp, recursive: true);
    }

    [Fact]
    public void UntouchedDocumentsPreserveVerbatimFormattingIncludingStrippedCrlfAndBom()
    {
        const string original =
            "%YAML 1.1\r\n" +
            "%TAG !u! tag:unity3d.com,2011:\r\n" +
            "--- !u!1 &123456789 stripped\r\n" +
            "GameObject:\r\n" +
            "  m_CorrespondingSourceObject: {fileID: 100000, guid: aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa, type: 3}\r\n" +
            "  m_PrefabInstance: {fileID: 987654321}\r\n" +
            "  m_Name: \r\n" +
            "--- !u!114 &-424242\r\n" +
            "MonoBehaviour:\r\n" +
            "  m_Script: {fileID: 11500000, guid: 11111111111111111111111111111111, type: 3}\r\n" +
            "  m_Count: 5\r\n";

        var path = Path.Combine(_temp, "Scene.unity");
        File.WriteAllBytes(path, [0xEF, 0xBB, 0xBF, .. Encoding.UTF8.GetBytes(original)]);

        var yaml = UnityYamlFile.Load(path);
        Assert.True(yaml.HasBom);
        Assert.Equal("\r\n", yaml.NewLine);
        Assert.False(yaml.IsModified);
        Assert.Equal(2, yaml.Documents.Count);
        Assert.Equal(original, yaml.ToYamlString());

        var strippedDoc = yaml.FindByFileId(123456789);
        Assert.NotNull(strippedDoc);
        Assert.True(strippedDoc.IsStripped);
        Assert.Equal("GameObject", strippedDoc.PeekRootTypeName());
        Assert.False(strippedDoc.IsParsed);

        // Edit only the second document; the first document must remain byte-for-byte untouched.
        var monoDoc = yaml.FindByFileId(-424242);
        Assert.NotNull(monoDoc);
        var body = monoDoc.EditBody();
        body.SetInt64("m_Count", 99);
        body.SetObjectRef("m_Script", new UnityObjectRef(11500000, "22222222222222222222222222222222", 3));

        Assert.True(yaml.IsModified);
        Assert.False(strippedDoc.IsParsed);

        yaml.Save(path);
        Assert.False(yaml.IsModified);

        var savedBytes = File.ReadAllBytes(path);
        Assert.Equal([0xEF, 0xBB, 0xBF], savedBytes[..3]);

        var savedText = Encoding.UTF8.GetString(savedBytes, 3, savedBytes.Length - 3);
        Assert.Contains(
            "--- !u!1 &123456789 stripped\r\nGameObject:\r\n  m_CorrespondingSourceObject: {fileID: 100000, guid: aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa, type: 3}\r\n  m_PrefabInstance: {fileID: 987654321}\r\n  m_Name: \r\n",
            savedText,
            StringComparison.Ordinal);
        Assert.Contains(
            "m_Script: {fileID: 11500000, guid: 22222222222222222222222222222222, type: 3}\r\n",
            savedText,
            StringComparison.Ordinal);
        Assert.Contains("m_Count: 99\r\n", savedText, StringComparison.Ordinal);
    }

    [Fact]
    public void ParsesAndRewritesStrippedDocumentRefsDuplicateKeysAndHeaderlessMeta()
    {
        const string prefabText = """
            %YAML 1.1
            %TAG !u! tag:unity3d.com,2011:
            --- !u!1 &100 stripped
            GameObject:
              m_CorrespondingSourceObject: {fileID: 10, guid: aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa, type: 3}
              m_Tag: First
              m_Tag: Second
              m_Nested:
              - {fileID: 20}
              - {fileID: 30, guid: bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb, type: 2}
            """;

        var yaml = UnityYamlFile.Parse(prefabText);
        var doc = Assert.Single(yaml.Documents);
        Assert.True(doc.IsStripped);
        Assert.Equal("Second", doc.Body?.GetString("m_Tag"));

        var refs = doc.FindObjectRefs().ToList();
        Assert.Equal(3, refs.Count);
        Assert.Equal("m_CorrespondingSourceObject", refs[0].PropertyName);
        Assert.Equal(new UnityObjectRef(10, "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa", 3), refs[0].Reference);
        Assert.Equal(new UnityObjectRef(20), refs[1].Reference);
        Assert.Equal(new UnityObjectRef(30, "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb", 2), refs[2].Reference);

        new UnityObjectRef(30, "cccccccccccccccccccccccccccccccc", 3).WriteTo(refs[2].Node);
        doc.MarkDirty();

        var reparsed = UnityYamlFile.Parse(yaml.ToYamlString());
        var reparsedDoc = Assert.Single(reparsed.Documents);
        Assert.True(reparsedDoc.IsStripped);
        Assert.Equal(1, reparsedDoc.ClassId);
        Assert.Equal(100, reparsedDoc.FileId);
        Assert.Equal(
            new UnityObjectRef(30, "cccccccccccccccccccccccccccccccc", 3),
            reparsedDoc.FindObjectRefs().Last().Reference);

        const string metaText = """
            fileFormatVersion: 2
            guid: 1234567890abcdef1234567890abcdef
            MonoImporter:
              executionOrder: 0
            """;

        var meta = UnityYamlFile.Parse(metaText);
        Assert.False(meta.IsMultiDocument);
        var metaDoc = Assert.Single(meta.Documents);
        Assert.False(metaDoc.HasHeader);
        Assert.Equal("1234567890abcdef1234567890abcdef", metaDoc.Root.GetString("guid"));

        metaDoc.EditRoot().GetOrCreateMapping("MonoImporter").SetInt64("executionOrder", -100);
        var reparsedMeta = UnityYamlFile.Parse(meta.ToYamlString());
        Assert.True(reparsedMeta.Documents[0].Root.TryGetByPath(out var orderNode, "MonoImporter", "executionOrder"));
        Assert.Equal("-100", Assert.IsType<YamlScalarNode>(orderNode).Value);
    }

    [Fact]
    public void TryLoadSkipsBinaryAssetsAndSupportsDocumentAddRemoveAndEmptyBodies()
    {
        var binaryPath = Path.Combine(_temp, "Binary.asset");
        File.WriteAllBytes(binaryPath, [0x00, 0x00, 0x00, 0x20, 0x00, 0x01, 0x02, 0x03]);
        Assert.False(UnityYamlFile.IsYamlTextFile(binaryPath));
        Assert.False(UnityYamlFile.TryLoad(binaryPath, out _));

        const string withBlankBody = "%YAML 1.1\n--- !u!114 &1\n\n--- !u!114 &2\nMonoBehaviour:\n  m_Enabled: 1\n";
        var parsedBlank = UnityYamlFile.Parse(withBlankBody);
        Assert.Equal(withBlankBody, parsedBlank.ToYamlString());

        var created = UnityYamlFile.CreateEmpty();
        var body = new YamlMappingNode();
        body.SetBoolAsInt("m_Enabled", true);
        body.SetObjectRef("m_Script", new UnityObjectRef(11500000, "abcdef0123456789abcdef0123456789", 3));
        var seq = body.GetOrCreateSequence("m_Items");
        seq.Add(new YamlScalarNode("Alpha"));
        seq.Add(new YamlScalarNode("Beta"));

        var newDoc = new UnityYamlDocument(114, 11400000, "MonoBehaviour", body);
        created.AddDocument(newDoc);

        var rendered = created.ToYamlString();
        Assert.Contains("  m_Items:\n  - Alpha\n  - Beta\n", rendered, StringComparison.Ordinal);
        Assert.Contains("m_Script: {fileID: 11500000, guid: abcdef0123456789abcdef0123456789, type: 3}", rendered, StringComparison.Ordinal);

        Assert.True(created.RemoveDocument(newDoc));
        Assert.Empty(created.Documents);
        Assert.Equal("%YAML 1.1\n%TAG !u! tag:unity3d.com,2011:\n", created.ToYamlString());
    }
}
