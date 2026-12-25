using System.Text.Json;
using AsmResolver.DotNet;
using AsmResolver.DotNet.Code.Cil;
using AsmResolver.DotNet.Signatures;
using AsmResolver.PE.DotNet.Cil;
using AsmResolver.PE.DotNet.Metadata.Tables;
using CliWrap;
using CliWrap.Buffered;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using System.Text;
using Sfm.Tools.Services.Mono;
using Sfm.Tools.Services.Roslyn;
using Xunit;

namespace Sfm.Tools.Tests;

public sealed class MonoReconstructionTests
{
    private const string HelperSource = """
        namespace Demo
        {

            public class BaseService
            {
                public virtual string Compute(float scale) => scale.ToString();
            }

            public class DerivedService : BaseService
            {
                public override string Compute(float scale) => "derived:" + scale;
            }
        }
        """;

    private const string TargetSource = """
        using System;

        namespace Demo
        {

            public class TargetWorker
            {
                public const char Separator = ':';
                public struct Pair { public int X; public int Y; }

                public string LastLabel = "";
                private Pair _pair = new Pair { X = 1, Y = 2 };
                private DerivedService _service = new DerivedService();

                public int ReadPairX() => _pair.X;

                public string Run()
                {
                    try
                    {
                        int ODOOOQOOOC = 1;
                        LastLabel = string.Format("{0}:ready{1}", _service.Compute(3.75f), ODOOOQOOOC);
                        return LastLabel;
                    }
                    catch (InvalidOperationException)
                    {
                        return "fallback";
                    }
                }
            }
        }
        """;

    [Fact]
    public async Task MonoReconstructCheck_EndToEndCli_UnwrapsProxy_HandlesVirtualSlotAndInvalidNames_AndDetectsDrops()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"sfm-mono-reconstruct-{Guid.NewGuid():N}");
        var managedDir = Path.Combine(tempDir, "original", "files", "Demo_Data", "Managed");
        var srcDir = Path.Combine(tempDir, "src");
        Directory.CreateDirectory(managedDir);
        Directory.CreateDirectory(srcDir);

        try
        {
            File.WriteAllText(Path.Combine(tempDir, "game.yaml"), """
                game:
                  name: Demo
                  version: "1.0"
                  exeName: Demo
                  dataDir: Demo_Data
                  unityVersion: 2022.3.26f1
                  langVersion: "9.0"
                  scriptingBackend: mono
                datasets:
                  managedDir: original/files/Demo_Data/Managed
                """);

            var bclRefs = RoslynReferenceLoader.ResolveBclReferenceAssemblies().ToList();
            foreach (var bclPath in bclRefs)
            {
                var name = Path.GetFileName(bclPath);
                if (name is "System.Runtime.dll" or "mscorlib.dll" or "netstandard.dll")
                    File.Copy(bclPath, Path.Combine(managedDir, name), overwrite: true);
            }

            var asmPath = Path.Combine(managedDir, "Assembly-CSharp.dll");
            CompileSyntheticMonoAssembly(asmPath, bclRefs, HelperSource, TargetSource);
            InjectObfuscatorProxyAndInvalidMembers(asmPath);

            var cleanFile = Path.Combine(srcDir, "TargetWorker.cs");
            // Candidate uses C# interpolated string syntax while the original Mono DLL emits ldstr "{0}:ready{1}".
            var candidateSource = TargetSource.Replace(
                "string.Format(\"{0}:ready{1}\", _service.Compute(3.75f), ODOOOQOOOC)",
                "$\"{_service.Compute(3.75f)}:ready{ODOOOQOOOC}\"");
            File.WriteAllText(cleanFile, candidateSource);

            // 1. Clean candidate passes via real CLI (virtual call DerivedService.Compute -> BaseService.Compute,
            //    PrivateScope proxy unwrapped, invalid-identifier numeric field/method skipped).
            var (cleanCode, cleanJson) = await RunCliJson(
                "reconstruct", "check",
                "--file", cleanFile,
                "--type", "Demo.TargetWorker",
                "--assembly", "Assembly-CSharp",
                "--repo-root", tempDir);
            Assert.True(cleanCode == 0, $"Expected exit 0, got {cleanCode}: {cleanJson}");
            Assert.True(cleanJson.GetProperty("passed").GetBoolean());
            // .ctor, ReadPairX (ldflda read must NOT demand stfld), Run (interpolated string -> "{0}:ready{1}"), and 97779.
            Assert.Equal(4, cleanJson.GetProperty("nativeCoverage").GetProperty("checkedMethods").GetInt32());

            // 2. Dropping calls, string literal, field write, float constant, and catch handler fails semantic checks.
            var brokenFile = Path.Combine(srcDir, "TargetWorker.broken.cs");
            File.WriteAllText(brokenFile, """
                namespace Demo
                {

                    public class TargetWorker
                    {
                        public const char Separator = ':';
                        public struct Pair { public int X; public int Y; }

                        public string LastLabel = "";
                        private Pair _pair = new Pair { X = 1, Y = 2 };
                        private DerivedService _service = new DerivedService();

                        public int ReadPairX() => _pair.X;

                        public string Run() => "";
                    }
                }
                """);
            var (brokenCode, brokenJson) = await RunCliJson(
                "reconstruct", "check",
                "--file", brokenFile,
                "--type", "Demo.TargetWorker",
                "--assembly", "Assembly-CSharp",
                "--repo-root", tempDir);
            Assert.Equal(1, brokenCode);
            Assert.False(brokenJson.GetProperty("passed").GetBoolean());
            var sem = brokenJson.GetProperty("semanticMismatches").EnumerateArray().Select(e => e.GetString() ?? "").ToList();
            Assert.Contains(sem, m => m.Contains("BaseService.Compute"));
            Assert.Contains(sem, m => m.Contains(":ready"));
            Assert.Contains(sem, m => m.Contains("LastLabel"));
            Assert.Contains(sem, m => m.Contains("3.75"));
            Assert.Contains(sem, m => m.Contains("catch handler"));

            // 2b. ILSpy ASCII hex-escaped invisible-Unicode obfuscator proxy identifiers must fail ArtifactScanner.
            var hexObfFile = Path.Combine(srcDir, "TargetWorker.hexobf.cs");
            File.WriteAllText(hexObfFile, candidateSource.Replace(
                "_service.Compute(3.75f)",
                "_206B_206A_200D_206D_202E(_service, 3.75f)")
                .Replace(
                    "public int ReadPairX() => _pair.X;",
                    "public int ReadPairX() => _pair.X;\n    private static string _206B_206A_200D_206D_202E(DerivedService s, float f) => s.Compute(f);"));
            var (hexCode, hexJson) = await RunCliJson(
                "reconstruct", "check",
                "--file", hexObfFile,
                "--type", "Demo.TargetWorker",
                "--assembly", "Assembly-CSharp",
                "--repo-root", tempDir);
            Assert.Equal(1, hexCode);
            Assert.False(hexJson.GetProperty("passed").GetBoolean());
            var artifacts = hexJson.GetProperty("artifacts").EnumerateArray()
                .Select(a => a.GetProperty("rule").GetString() ?? "")
                .ToList();
            Assert.Contains("ObfuscatedIdentifier", artifacts);

            // 2c. Hardcoded metadata token lookup (Module.ResolveMethod(0x...)) must fail ArtifactScanner,
            //     and renamed obfuscated helpers that drop a field read or leave a parameter unused must fail MonoFactsVerifier.
            var badHelperFile = Path.Combine(srcDir, "TargetWorker.badhelper.cs");
            File.WriteAllText(badHelperFile, candidateSource.Replace(
                "public int ReadPairX() => _pair.X;",
                """
                public int ReadPairX() => _pair.X;
                    private void RenamedHelper(bool unusedBranch)
                    {
                        _ = typeof(TargetWorker).Module.ResolveMethod(0x06000001);
                    }
                """));
            var (badHelperCode, badHelperJson) = await RunCliJson(
                "reconstruct", "check",
                "--file", badHelperFile,
                "--type", "Demo.TargetWorker",
                "--assembly", "Assembly-CSharp",
                "--repo-root", tempDir);
            Assert.Equal(1, badHelperCode);
            Assert.False(badHelperJson.GetProperty("passed").GetBoolean());
            var badArtifacts = badHelperJson.GetProperty("artifacts").EnumerateArray()
                .Select(a => a.GetProperty("rule").GetString() ?? "")
                .ToList();
            Assert.Contains("HardcodedMetadataToken", badArtifacts);
            var badSem = badHelperJson.GetProperty("semanticMismatches").EnumerateArray()
                .Select(e => e.GetString() ?? "")
                .ToList();
            Assert.Contains(badSem, m => m.Contains("LastLabel") && m.Contains("obfuscated helper"));
            Assert.Contains(badSem, m => m.Contains("unusedBranch"));

        }
        finally
        {
            if (Directory.Exists(tempDir))
                Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public async Task MonoReconstructTriage_ResolvesTransitiveTypeForwardedReferencesFromManagedDir()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"sfm-mono-triage-{Guid.NewGuid():N}");
        var managedDir = Path.Combine(tempDir, "original", "files", "Demo_Data", "Managed");
        var decompiledDir = Path.Combine(tempDir, "extracted", "decompiled-cs", "output", "cs-code", "InternalDebug");
        Directory.CreateDirectory(managedDir);
        Directory.CreateDirectory(decompiledDir);

        try
        {
            File.WriteAllText(Path.Combine(tempDir, "game.yaml"), """
                game:
                  name: Demo
                  version: "1.0"
                  exeName: Demo
                  dataDir: Demo_Data
                  unityVersion: 2022.3.26f1
                  langVersion: "9.0"
                  scriptingBackend: mono
                datasets:
                  managedDir: original/files/Demo_Data/Managed
                  decompiledRoot: extracted/decompiled-cs/output/cs-code
                """);

            var bclRefs = RoslynReferenceLoader.ResolveBclReferenceAssemblies()
                .Select(p => MetadataReference.CreateFromFile(p))
                .Cast<MetadataReference>()
                .ToList();

            var ct = TestContext.Current.CancellationToken;
            var coreDll = Path.Combine(managedDir, "UnityEngine.CoreModule.dll");
            var coreComp = CSharpCompilation.Create(
                "UnityEngine.CoreModule",
                [CSharpSyntaxTree.ParseText("namespace UnityEngine { public static class Debug { public static void Log(object msg) {} } }", cancellationToken: ct)],
                bclRefs,
                new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
            var coreEmit = coreComp.Emit(coreDll, cancellationToken: ct);
            Assert.True(coreEmit.Success, string.Join(Environment.NewLine, coreEmit.Diagnostics));

            var facadeDll = Path.Combine(managedDir, "UnityEngine.dll");
            var facadeComp = CSharpCompilation.Create(
                "UnityEngine",
                [CSharpSyntaxTree.ParseText("[assembly: System.Runtime.CompilerServices.TypeForwardedTo(typeof(UnityEngine.Debug))]", cancellationToken: ct)],
                [.. bclRefs, MetadataReference.CreateFromFile(coreDll)],
                new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
            var facadeEmit = facadeComp.Emit(facadeDll, cancellationToken: ct);
            Assert.True(facadeEmit.Success, string.Join(Environment.NewLine, facadeEmit.Diagnostics));

            // Raw ILSpy csproj only lists direct PE AssemblyRef (UnityEngine.dll), omitting UnityEngine.CoreModule.dll.
            File.WriteAllText(Path.Combine(decompiledDir, "InternalDebug.csproj"), """
                <Project Sdk="Microsoft.NET.Sdk">
                  <PropertyGroup>
                    <AssemblyName>InternalDebug</AssemblyName>
                    <TargetFramework>net20</TargetFramework>
                    <OutputType>Library</OutputType>
                    <LangVersion>9.0</LangVersion>
                  </PropertyGroup>
                  <ItemGroup>
                    <Reference Include="UnityEngine">
                      <HintPath>../../../../../original/files/Demo_Data/Managed/UnityEngine.dll</HintPath>
                    </Reference>
                  </ItemGroup>
                </Project>
                """);

            File.WriteAllText(Path.Combine(decompiledDir, "Logger.cs"), """
                using UnityEngine;

                namespace InternalDebug
                {
                    public static class Logger
                    {
                        public static void Emit(string text) => Debug.Log(text);
                    }
                }
                """);

            var (exitCode, json) = await RunCliJson(
                "reconstruct", "triage",
                "--assembly", "InternalDebug",
                "--repo-root", tempDir);
            Assert.True(exitCode == 0, $"Expected exit 0, got {exitCode}: {json}");
            Assert.Equal(0, json.GetProperty("summary").GetProperty("totalCompileErrors").GetInt32());
        }
        finally
        {
            if (Directory.Exists(tempDir))
                Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public void FormatFieldDeclaration_EscapesStringAndCharConstants()
    {
        var module = new ModuleDefinition("ConstTest.dll", KnownCorLibs.SystemRuntime_v8_0_0_0);
        var raw = "a\"b\\c\nd";
        var field = new FieldDefinition(
            "Escaped",
            FieldAttributes.Public | FieldAttributes.Static | FieldAttributes.Literal,
            module.CorLibTypeFactory.String)
        {
            Constant = new Constant(ElementType.String, new DataBlobSignature(Encoding.Unicode.GetBytes(raw))),
        };

        Assert.Equal(
            """public const string Escaped = "a\"b\\c\nd";""",
            MonoDeclarationFormatter.FormatFieldDeclaration(field, isEnum: false));
    }

    private static async Task<(int ExitCode, JsonElement Json)> RunCliJson(params string[] args)
    {
        var toolDll = Path.Combine(AppContext.BaseDirectory, "Sfm.Tools.dll");
        var result = await Cli.Wrap("dotnet")
            .WithArguments([toolDll, .. args])
            .WithValidation(CommandResultValidation.None)
            .ExecuteBufferedAsync();

        var stdout = result.StandardOutput;
        var start = stdout.IndexOf('{');
        Assert.True(start >= 0, $"Expected JSON output (exit={result.ExitCode}), stdout={stdout}, stderr={result.StandardError}");
        using var doc = JsonDocument.Parse(stdout[start..]);
        return (result.ExitCode, doc.RootElement.Clone());
    }

    private static void CompileSyntheticMonoAssembly(string outputPath, List<string> bclPaths, params string[] sources)
    {
        var refs = bclPaths.Select(p => MetadataReference.CreateFromFile(p)).Cast<MetadataReference>().ToList();
        var trees = sources.Select(s => CSharpSyntaxTree.ParseText(s)).ToArray();
        var compilation = CSharpCompilation.Create(
            "Assembly-CSharp",
            trees,
            refs,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, optimizationLevel: OptimizationLevel.Release));

        var emit = compilation.Emit(outputPath);
        Assert.True(emit.Success, string.Join(Environment.NewLine, emit.Diagnostics));
    }

    private static void InjectObfuscatorProxyAndInvalidMembers(string assemblyPath)
    {
        var module = ModuleDefinition.FromFile(assemblyPath);
        var worker = module.TopLevelTypes.Single(t => t.FullName == "Demo.TargetWorker");
        var baseService = module.TopLevelTypes.Single(t => t.FullName == "Demo.BaseService");
        var computeMethod = baseService.Methods.Single(m => m.Name == "Compute");

        var proxySig = MethodSignature.CreateStatic(
            module.CorLibTypeFactory.String,
            [baseService.ToTypeSignature(), module.CorLibTypeFactory.Single]);
        var proxy = new MethodDefinition(
            "\u206b\u202b\u202e$PST06000001",
            MethodAttributes.Static | MethodAttributes.CompilerControlled,
            proxySig);
        var proxyBody = new CilMethodBody();
        proxyBody.Instructions.Add(CilOpCodes.Ldarg_0);
        proxyBody.Instructions.Add(CilOpCodes.Ldarg_1);
        proxyBody.Instructions.Add(CilOpCodes.Callvirt, computeMethod);
        proxyBody.Instructions.Add(CilOpCodes.Ret);
        proxy.CilMethodBody = proxyBody;
        worker.Methods.Add(proxy);

        var runMethod = worker.Methods.Single(m => m.Name == "Run");
        var rewritten = false;
        foreach (var ins in runMethod.CilMethodBody!.Instructions)
        {
            if (ins.OpCode.Code == CilCode.Callvirt &&
                ins.Operand is IMethodDescriptor md &&
                md.Name == "Compute")
            {
                ins.OpCode = CilOpCodes.Call;
                ins.Operand = proxy;
                rewritten = true;
            }
        }

        Assert.True(rewritten);

        worker.Fields.Add(new FieldDefinition(
            "88777",
            FieldAttributes.Private,
            new FieldSignature(module.CorLibTypeFactory.Int32)));
        var numericMethod = new MethodDefinition(
            "97779",
            MethodAttributes.Private,
            MethodSignature.CreateInstance(module.CorLibTypeFactory.Void));
        var numericBody = new CilMethodBody();
        var lastLabelField = worker.Fields.Single(f => f.Name == "LastLabel");
        numericBody.Instructions.Add(CilOpCodes.Ldarg_0);
        numericBody.Instructions.Add(CilOpCodes.Ldfld, lastLabelField);
        numericBody.Instructions.Add(CilOpCodes.Pop);
        numericBody.Instructions.Add(CilOpCodes.Ret);
        numericMethod.CilMethodBody = numericBody;
        worker.Methods.Add(numericMethod);

        module.Write(assemblyPath);
    }
}
