using System.Text.Json;
using CliWrap;
using CliWrap.Buffered;
using Xunit;

namespace Sfm.Tools.Tests;

public sealed class UnityToolsTests : IDisposable
{
    private readonly string _temp = Directory.CreateTempSubdirectory("sfm-unity-").FullName;

    public void Dispose() => Directory.Delete(_temp, true);

    [Fact]
    public async Task LowerRewritesModernSyntaxToCSharp9WhilePreservingXmlDocs()
    {
        var inputDir = Path.Combine(_temp, "in");
        var outputDir = Path.Combine(_temp, "out");
        Directory.CreateDirectory(inputDir);

        await File.WriteAllTextAsync(Path.Combine(inputDir, "Sample.cs"), """
            using System;

            namespace Demo.Sample;

            /// <summary>Primary-constructor sample with C# 14 field property.</summary>
            public sealed class Widget(int id)
            {
                private readonly int _id = id;

                /// <summary>Gets or sets the label.</summary>
                public string Label
                {
                    get => field;
                    set => field = value;
                }
            }
            """, TestContext.Current.CancellationToken);

        var result = await Cli.Wrap("dotnet")
            .WithArguments([
                typeof(Program).Assembly.Location,
                "lower",
                "--input",
                inputDir,
                "--output",
                outputDir,
            ])
            .WithValidation(CommandResultValidation.None)
            .ExecuteBufferedAsync(TestContext.Current.CancellationToken);

        Assert.Equal(0, result.ExitCode);
        using var doc = JsonDocument.Parse(result.StandardOutput);
        Assert.True(doc.RootElement.GetProperty("passed").GetBoolean());
        Assert.Equal(0, doc.RootElement.GetProperty("syntaxErrors").GetInt32());

        var lowered = await File.ReadAllTextAsync(Path.Combine(outputDir, "Sample.cs"), TestContext.Current.CancellationToken);
        Assert.Contains("namespace Demo.Sample\n{", lowered.Replace("\r\n", "\n"), StringComparison.Ordinal);
        Assert.Contains("public Widget(int id)", lowered, StringComparison.Ordinal);
        Assert.Contains("public string Label { get; set; }", lowered, StringComparison.Ordinal);
        Assert.Contains("/// <summary>Primary-constructor sample with C# 14 field property.</summary>", lowered, StringComparison.Ordinal);
        Assert.Contains("/// <summary>Gets or sets the label.</summary>", lowered, StringComparison.Ordinal);
    }

    [Fact]
    public async Task RebindRespectsDryRunRebindsDllScriptsAndIsIdempotent()
    {
        var projectDir = Path.Combine(_temp, "rebind-project");
        var pluginsDir = Path.Combine(projectDir, "Assets", "Plugins");
        var scriptsDir = Path.Combine(projectDir, "Assets", "ThirdParty", "SampleLib");
        var scenesDir = Path.Combine(projectDir, "Assets", "Scenes");
        Directory.CreateDirectory(pluginsDir);
        Directory.CreateDirectory(scriptsDir);
        Directory.CreateDirectory(scenesDir);

        const string dllGuid = "11111111111111111111111111111111";
        const string widgetGuid = "22222222222222222222222222222222";
        const string partialExtraGuid = "33333333333333333333333333333333";

        var dllMetaPath = Path.Combine(pluginsDir, "SampleLib.dll.meta");
        await File.WriteAllTextAsync(dllMetaPath, $"fileFormatVersion: 2\nguid: {dllGuid}\n", TestContext.Current.CancellationToken);

        // Two partial files declaring the same class: Widget.cs must win over Widget.Extra.cs
        await File.WriteAllTextAsync(Path.Combine(scriptsDir, "Widget.Extra.cs"), """
            namespace Demo.Sub
            {
                public partial class Widget { }
            }
            """, TestContext.Current.CancellationToken);
        await File.WriteAllTextAsync(Path.Combine(scriptsDir, "Widget.Extra.cs.meta"), $"fileFormatVersion: 2\nguid: {partialExtraGuid}\n", TestContext.Current.CancellationToken);

        await File.WriteAllTextAsync(Path.Combine(scriptsDir, "Widget.cs"), """
            namespace Demo.Sub;

            public partial class Widget { }
            """, TestContext.Current.CancellationToken);
        await File.WriteAllTextAsync(Path.Combine(scriptsDir, "Widget.cs.meta"), $"fileFormatVersion: 2\nguid: {widgetGuid}\n", TestContext.Current.CancellationToken);

        // Expected Unity DLL MonoScript fileID = int32_le(MD4(uint32_le(115) + "Demo.Sub" + "Widget")[0..4])
        const int widgetFileId = 778011167;
        const int missingFileId = -123456789;

        var prefabPath = Path.Combine(scenesDir, "Test.prefab");
        var originalPrefab = $$"""
            %YAML 1.1
            --- !u!114 &1
            MonoBehaviour:
              m_Script: {fileID: {{widgetFileId}}, guid: {{dllGuid}}, type: 3}
            --- !u!114 &2
            MonoBehaviour:
              m_Script: {fileID: {{missingFileId}}, guid: {{dllGuid}}, type: 3}
            """;
        await File.WriteAllTextAsync(prefabPath, originalPrefab, TestContext.Current.CancellationToken);

        // 1. --dry-run + --fail-on-unresolved must report 1 remapped, 1 unresolved, exit 1, and NOT mutate disk
        var dry = await RunUnityCliAsync(
            "rebind",
            "--project", projectDir,
            "--dll-meta", dllMetaPath,
            "--dry-run",
            "--fail-on-unresolved");
        Assert.Equal(1, dry.ExitCode);
        using (var doc = JsonDocument.Parse(dry.StandardOutput))
        {
            Assert.True(doc.RootElement.GetProperty("dryRun").GetBoolean());
            Assert.Equal(1, doc.RootElement.GetProperty("filesModified").GetInt32());
            Assert.Equal(1, doc.RootElement.GetProperty("scriptsRemapped").GetInt32());
            Assert.Equal(1, doc.RootElement.GetProperty("scriptsUnresolved").GetInt32());
        }

        Assert.Equal(originalPrefab, await File.ReadAllTextAsync(prefabPath, TestContext.Current.CancellationToken));

        // 2. Apply without --fail-on-unresolved rewrites the matched script to Widget.cs GUID (not Widget.Extra.cs)
        var apply = await RunUnityCliAsync(
            "rebind",
            "--project", projectDir,
            "--dll-meta", dllMetaPath);
        Assert.Equal(0, apply.ExitCode);
        var updatedPrefab = await File.ReadAllTextAsync(prefabPath, TestContext.Current.CancellationToken);
        Assert.Contains($"{{fileID: 11500000, guid: {widgetGuid}, type: 3}}", updatedPrefab, StringComparison.Ordinal);
        Assert.Contains($"{{fileID: {missingFileId}, guid: {dllGuid}, type: 3}}", updatedPrefab, StringComparison.Ordinal);

        // 3. Second run must be idempotent (0 files modified, 0 scripts remapped)
        var second = await RunUnityCliAsync(
            "rebind",
            "--project", projectDir,
            "--dll-meta", dllMetaPath);
        Assert.Equal(0, second.ExitCode);
        using (var doc = JsonDocument.Parse(second.StandardOutput))
        {
            Assert.Equal(0, doc.RootElement.GetProperty("filesModified").GetInt32());
            Assert.Equal(0, doc.RootElement.GetProperty("scriptsRemapped").GetInt32());
            Assert.Equal(1, doc.RootElement.GetProperty("scriptsUnresolved").GetInt32());
        }
    }

    private static Task<BufferedCommandResult> RunUnityCliAsync(params string[] unityArgs)
    {
        var args = new List<string> { typeof(Program).Assembly.Location, "unity" };
        args.AddRange(unityArgs);
        return Cli.Wrap("dotnet")
            .WithArguments(args)
            .WithValidation(CommandResultValidation.None)
            .ExecuteBufferedAsync(TestContext.Current.CancellationToken)
            .Task;
    }
}
