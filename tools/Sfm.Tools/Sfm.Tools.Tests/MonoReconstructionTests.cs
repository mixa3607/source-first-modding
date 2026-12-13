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
using Microsoft.Data.Sqlite;
using Xunit;

namespace Sfm.Tools.Tests;

public sealed class MonoReconstructionTests
{
    private const string HelperSource = """
        namespace Demo;

        public class BaseService
        {
            public virtual string Compute(float scale) => scale.ToString();
        }

        public class DerivedService : BaseService
        {
            public override string Compute(float scale) => "derived:" + scale;
        }
        """;

    private const string TargetSource = """
        using System;

        namespace Demo;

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
        """;

    [Fact]
    public async Task MonoReconstructAndPolish_EndToEndCli_UnwrapsProxy_HandlesVirtualSlotAndInvalidNames_AndDetectsDrops()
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
                  scriptingBackend: mono
                datasets:
                  managedDir: original/files/Demo_Data/Managed
                """);

            var bclRefs = CollectBclRefs();
            foreach (var bclPath in bclRefs)
            {
                var name = Path.GetFileName(bclPath);
                if (name is "System.Runtime.dll" or "System.Private.CoreLib.dll" or "mscorlib.dll" or "netstandard.dll")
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
            Assert.Equal(0, cleanCode);
            Assert.True(cleanJson.GetProperty("passed").GetBoolean());
            // .ctor, ReadPairX (ldflda read must NOT demand stfld), Run (interpolated string -> "{0}:ready{1}"), and 97779.
            Assert.Equal(4, cleanJson.GetProperty("nativeCoverage").GetProperty("checkedMethods").GetInt32());

            // 2. Dropping calls, string literal, field write, float constant, and catch handler fails semantic checks.
            var brokenFile = Path.Combine(srcDir, "TargetWorker.broken.cs");
            File.WriteAllText(brokenFile, """
                namespace Demo;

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

            // 3. reconstruct mono-il annotates PrivateScope proxy calls by default and hides annotations with --raw.
            var (ilCode, ilJson) = await RunCliJson(
                "reconstruct", "mono-il",
                "--managed-dir", managedDir,
                "--assembly", "Assembly-CSharp",
                "--type", "Demo.TargetWorker",
                "--target", "Run");
            Assert.Equal(0, ilCode);
            Assert.Contains("proxy -> Demo.BaseService::Compute", ilJson.GetProperty("text").GetString());

            var (rawIlCode, rawIlJson) = await RunCliJson(
                "reconstruct", "mono-il",
                "--managed-dir", managedDir,
                "--assembly", "Assembly-CSharp",
                "--type", "Demo.TargetWorker",
                "--target", "Run",
                "--raw");
            Assert.Equal(0, rawIlCode);
            Assert.DoesNotContain("proxy ->", rawIlJson.GetProperty("text").GetString());

            // 4. reconstruct mono-index builds a queryable SQLite metadata + string index.
            var indexPath = Path.Combine(tempDir, "mono-index.sqlite");
            var (idxCode, idxJson) = await RunCliJson(
                "reconstruct", "mono-index",
                "--managed-dir", managedDir,
                "--assembly", "Assembly-CSharp",
                "--output", indexPath);
            Assert.Equal(0, idxCode);
            Assert.True(idxJson.GetProperty("typesIndexed").GetInt32() >= 3);
            Assert.True(idxJson.GetProperty("stringsIndexed").GetInt32() >= 2);
            using (var conn = new SqliteConnection($"Data Source={indexPath};Mode=ReadOnly;Pooling=False"))
            {
                conn.Open();
                using var cmd = conn.CreateCommand();
                cmd.CommandText = "SELECT COUNT(*) FROM strings WHERE value = '{0}:ready{1}'";
                Assert.Equal(1L, (long)cmd.ExecuteScalar()!);

                cmd.CommandText = "SELECT declaration FROM fields WHERE name = 'Separator'";
                Assert.Contains("':'", (string?)cmd.ExecuteScalar() ?? "");
            }

            // 5. polish scan recognizes obfuscated identifier 'ODOOOQOOOC' as uninformative.
            var projDir = Path.Combine(tempDir, "polish-proj");
            Directory.CreateDirectory(projDir);
            File.WriteAllText(Path.Combine(projDir, "Helper.cs"), HelperSource);
            File.WriteAllText(Path.Combine(projDir, "TargetWorker.cs"), TargetSource);
            var csprojPath = Path.Combine(projDir, "Assembly-CSharp.csproj");
            File.WriteAllText(csprojPath, """
                <Project Sdk="Microsoft.NET.Sdk">
                  <PropertyGroup>
                    <OutputType>Library</OutputType>
                    <TargetFramework>net10.0</TargetFramework>
                  </PropertyGroup>
                </Project>
                """);
            var (scanCode, scanJson) = await RunCliJson("polish", "scan", "--project", csprojPath, "--top", "5");
            Assert.Equal(0, scanCode);
            var workerEntry = scanJson.GetProperty("entries").EnumerateArray()
                .Single(e => e.GetProperty("relativePath").GetString() == "TargetWorker.cs");
            Assert.True(workerEntry.GetProperty("sampleCounts").TryGetProperty("ODOOOQOOOC", out _));
        }
        finally
        {
            if (Directory.Exists(tempDir))
                Directory.Delete(tempDir, recursive: true);
        }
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

    private static List<string> CollectBclRefs()
    {
        var tpa = (AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES") as string ?? "")
            .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries);
        return tpa
            .Where(File.Exists)
            .Where(p =>
            {
                var name = Path.GetFileName(p);
                return name.StartsWith("System.", StringComparison.OrdinalIgnoreCase) ||
                       name.Equals("mscorlib.dll", StringComparison.OrdinalIgnoreCase) ||
                       name.Equals("netstandard.dll", StringComparison.OrdinalIgnoreCase);
            })
            .ToList();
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
