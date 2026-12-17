using System.Text;
using Sfm.Tools.Services.Unity.Yaml;
using Xunit;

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

        Assert.True(UnityYamlFile.TryLoad(path, out var yaml));
        Assert.NotNull(yaml);
        Assert.True(yaml.HasBom);
        Assert.Equal("\r\n", yaml.NewLine);
        Assert.False(yaml.IsModified);
        Assert.Equal(2, yaml.Documents.Count);
        Assert.Equal(original, yaml.ToYamlString());

        var strippedDoc = yaml.Documents[0];
        var monoDoc = yaml.Documents[1];
        Assert.False(strippedDoc.IsParsed);

        var scriptMatch = Assert.Single(monoDoc.FindObjectRefs());
        new UnityObjectRef(11500000, "22222222222222222222222222222222", 3).WriteTo(scriptMatch.Node);
        monoDoc.MarkDirty();

        Assert.True(yaml.IsModified);
        Assert.False(strippedDoc.IsParsed);

        var savedText = yaml.ToYamlString();
        Assert.Contains(
            "--- !u!1 &123456789 stripped\r\nGameObject:\r\n  m_CorrespondingSourceObject: {fileID: 100000, guid: aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa, type: 3}\r\n  m_PrefabInstance: {fileID: 987654321}\r\n  m_Name: \r\n",
            savedText,
            StringComparison.Ordinal);
        Assert.Contains(
            "m_Script: {fileID: 11500000, guid: 22222222222222222222222222222222, type: 3}\r\n",
            savedText,
            StringComparison.Ordinal);
    }

    [Fact]
    public void TryLoadSkipsBinaryAssetsAndHandlesDuplicateKeysAndBlankBodies()
    {
        var binaryPath = Path.Combine(_temp, "Binary.asset");
        File.WriteAllBytes(binaryPath, [0x00, 0x00, 0x00, 0x20, 0x00, 0x01, 0x02, 0x03]);
        Assert.False(UnityYamlFile.TryLoad(binaryPath, out _));

        const string withBlankBody = "%YAML 1.1\n--- !u!114 &1\n\n--- !u!114 &2\nMonoBehaviour:\n  m_Enabled: 1\n";
        Assert.Equal(withBlankBody, UnityYamlFile.Parse(withBlankBody).ToYamlString());

        const string prefabText = """
            %YAML 1.1
            %TAG !u! tag:unity3d.com,2011:
            --- !u!1 &100 stripped
            GameObject:
              m_Tag: First
              m_Tag: Second
              m_Nested:
              - {fileID: 20}
              - {fileID: 30, guid: bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb, type: 2}
            """;

        var yaml = UnityYamlFile.Parse(prefabText);
        var doc = Assert.Single(yaml.Documents);
        var refs = doc.FindObjectRefs().ToList();
        Assert.Equal(2, refs.Count);
        Assert.Equal(new UnityObjectRef(20), refs[0].Reference);
        Assert.Equal(new UnityObjectRef(30, "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb", 2), refs[1].Reference);

        new UnityObjectRef(30, "cccccccccccccccccccccccccccccccc", 3).WriteTo(refs[1].Node);
        doc.MarkDirty();

        var reparsed = UnityYamlFile.Parse(yaml.ToYamlString());
        Assert.Equal(
            new UnityObjectRef(30, "cccccccccccccccccccccccccccccccc", 3),
            reparsed.Documents[0].FindObjectRefs().Last().Reference);
    }
}
