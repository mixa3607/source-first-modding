using System.Text.Json;
using System.Xml.Linq;
using CliWrap;
using CliWrap.Buffered;
using Xunit;

namespace Sfm.Tools.Tests;

public sealed class DatasetIndexAndRetargetTests : IDisposable
{
    private readonly string _temp = Path.Combine(Path.GetTempPath(), $"sfm-dataset-tests-{Guid.NewGuid():N}");

    public DatasetIndexAndRetargetTests()
    {
        Directory.CreateDirectory(_temp);
    }

    public void Dispose()
    {
        if (Directory.Exists(_temp))
            Directory.Delete(_temp, recursive: true);
    }

    [Fact]
    public async Task ReconstructRetargetCsproj_RewritesFrameworkAndNonBclReferences()
    {
        var workDir = Path.Combine(_temp, "work", "Assembly-CSharp");
        var finalDir = Path.Combine(_temp, "output", "Assembly-CSharp");
        var refDir = Path.Combine(_temp, "DummyDll");
        Directory.CreateDirectory(workDir);
        Directory.CreateDirectory(refDir);

        var csprojPath = Path.Combine(workDir, "Assembly-CSharp.csproj");
        await File.WriteAllTextAsync(csprojPath, """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup>
                <OutputType>Exe</OutputType>
                <TargetFramework>net472</TargetFramework>
                <AllowUnsafeBlocks>true</AllowUnsafeBlocks>
              </PropertyGroup>
              <ItemGroup>
                <Reference Include="OldRef" />
                <Compile Include="KeepInMixedGroup.cs" />
              </ItemGroup>
              <ItemGroup>
                <Compile Include="KeepMe.cs" />
              </ItemGroup>
            </Project>
            """, TestContext.Current.CancellationToken);

        foreach (var dll in new[]
                 {
                     "Assembly-CSharp.dll",
                     "mscorlib.dll",
                     "netstandard.dll",
                     "System.dll",
                     "System.Core.dll",
                     "Mono.Security.dll",
                     "UnityEngine.CoreModule.dll",
                     "ThirdParty.Lib.dll",
                 })
        {
            await File.WriteAllBytesAsync(Path.Combine(refDir, dll), [0x4D, 0x5A], TestContext.Current.CancellationToken);
        }

        var result = await RunToolAsync(
            "reconstruct", "retarget-csproj",
            "--project", csprojPath,
            "--ref-dir", refDir,
            "--assembly", "Assembly-CSharp",
            "--hint-base-dir", finalDir);

        Assert.Equal(0, result.ExitCode);
        using var json = JsonDocument.Parse(result.StandardOutput);
        Assert.Equal(2, json.RootElement.GetProperty("referencesWritten").GetInt32());

        var doc = XDocument.Load(csprojPath);
        var root = doc.Root!;
        Assert.Equal("Library", root.Descendants("OutputType").Single().Value);
        Assert.Equal("net10.0", root.Descendants("TargetFramework").Single().Value);
        Assert.Equal("true", root.Descendants("AllowUnsafeBlocks").Single().Value);
        Assert.Equal(["KeepInMixedGroup.cs", "KeepMe.cs"], root.Descendants("Compile").Select(c => c.Attribute("Include")!.Value));

        var refs = root.Descendants("Reference").ToList();
        Assert.Equal(["ThirdParty.Lib", "UnityEngine.CoreModule"], refs.Select(r => r.Attribute("Include")!.Value));
        Assert.Equal("../../DummyDll/UnityEngine.CoreModule.dll", refs[1].Element("HintPath")!.Value);
    }

    private static Task<BufferedCommandResult> RunToolAsync(params string[] args) =>
        Cli.Wrap("dotnet")
            .WithArguments([typeof(Program).Assembly.Location, .. args])
            .WithValidation(CommandResultValidation.None)
            .ExecuteBufferedAsync(TestContext.Current.CancellationToken)
            .Task;
}
