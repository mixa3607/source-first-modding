using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using CliWrap;
using Sfm.Common.Services;
using Sfm.Common.Services.Config;
using Xunit;

namespace Sfm.ShaderVerifier.Tests;

[Trait("Category", "WslInterop")]
public sealed class ShaderVerifierWslIntegrationTests : IDisposable
{
    private readonly string _temp = Directory.CreateTempSubdirectory("sfm-sv-wsl-").FullName;

    public void Dispose()
    {
        if (Directory.Exists(_temp))
            Directory.Delete(_temp, recursive: true);
    }

    [Fact]
    public async Task VerifiesPassAndDetectsColorPropertyAndLinkageFailuresEndToEnd()
    {
        var ct = TestContext.Current.CancellationToken;
        var unityDir = TryResolveUnityDir();
        Assert.SkipUnless(unityDir is not null, "No Unity Editor configured in game.local.yaml.");

        var verifierDll = typeof(ShaderVerificationRunner).Assembly.Location;
        Assert.True(File.Exists(verifierDll), $"Missing Sfm.ShaderVerifier.dll at '{verifierDll}'.");

        const string refShader = """
            Shader "SfmTest/MinimalColor"
            {
                Properties
                {
                    _Color ("Tint", Color) = (1, 1, 1, 1)
                }
                SubShader
                {
                    Pass
                    {
                        CGPROGRAM
                        #pragma vertex vert
                        #pragma fragment frag
                        #include "UnityCG.cginc"

                        fixed4 _Color;

                        struct appdata
                        {
                            float4 vertex : POSITION;
                            float2 uv : TEXCOORD0;
                        };

                        struct v2f
                        {
                            float4 pos : SV_POSITION;
                            float2 uv : TEXCOORD0;
                        };

                        v2f vert(appdata v)
                        {
                            v2f o;
                            o.pos = UnityObjectToClipPos(v.vertex);
                            o.uv = v.uv;
                            return o;
                        }

                        fixed4 frag(v2f i) : SV_Target
                        {
                            return _Color * fixed4(i.uv.x, i.uv.y, 0.5, 1.0);
                        }
                        ENDCG
                    }
                }
            }
            """;

        var refShaderPath = Path.Combine(_temp, "ref.shader");
        await File.WriteAllTextAsync(refShaderPath, refShader, FileOps.Utf8NoBom, ct);

        // 1. Bootstrap compile via USC to dump real golden DXBC + bindings for the installed Unity version.
        var dummyDxbc = Path.Combine(_temp, "dummy.dxbc");
        await File.WriteAllBytesAsync(dummyDxbc, [0, 0, 0, 0], ct);
        var goldenDir = Path.Combine(_temp, "golden");
        Directory.CreateDirectory(goldenDir);

        var bootstrapContract = Path.Combine(_temp, "bootstrap.contract.json");
        await WriteContractAsync(bootstrapContract, dummyDxbc, dummyDxbc, vsParamsJson: "{}", psParamsJson: "{}", ct);

        _ = await RunVerifierAsync(verifierDll, unityDir, bootstrapContract, refShaderPath, goldenDir, ct);

        var goldenVsDxbc = Path.Combine(goldenDir, "p0_vs_base.dxbc");
        var goldenPsDxbc = Path.Combine(goldenDir, "p0_ps_base.dxbc");
        var goldenVsBindings = Path.Combine(goldenDir, "p0_vs_base.bindings.json");
        var goldenPsBindings = Path.Combine(goldenDir, "p0_ps_base.bindings.json");
        Assert.True(File.Exists(goldenVsDxbc), "Bootstrap compile failed to produce golden VS DXBC.");
        Assert.True(File.Exists(goldenPsDxbc), "Bootstrap compile failed to produce golden PS DXBC.");
        Assert.Equal(-1, (await File.ReadAllBytesAsync(goldenVsDxbc, ct)).AsSpan().IndexOf("RDEF"u8));

        var realContract = Path.Combine(_temp, "real.contract.json");
        await WriteContractAsync(
            realContract,
            goldenVsDxbc,
            goldenPsDxbc,
            await File.ReadAllTextAsync(goldenVsBindings, Encoding.UTF8, ct),
            await File.ReadAllTextAsync(goldenPsBindings, Encoding.UTF8, ct),
            ct);

        // 2. Identical shader -> PASS with MAE == 0
        var (passExit, passDoc) = await RunVerifierAsync(verifierDll, unityDir, realContract, refShaderPath, null, ct);
        using (passDoc)
        {
            Assert.Equal(0, passExit);
            Assert.True(passDoc.RootElement.GetProperty("passed").GetBoolean());
            var v0 = passDoc.RootElement.GetProperty("variants")[0];
            Assert.True(v0.GetProperty("warpOk").GetBoolean());
            Assert.Equal("default", v0.GetProperty("warpProbeMode").GetString());
            Assert.Equal(0.0, v0.GetProperty("warpMae").GetDouble());
            Assert.True(v0.GetProperty("warpActivePixelsNew").GetInt32() > 0);
        }

        // 3. Mutated color -> FAIL on WARP
        var mutatedPath = Path.Combine(_temp, "mutated.shader");
        await File.WriteAllTextAsync(
            mutatedPath,
            refShader.Replace("0.5, 1.0", "0.1, 1.0", StringComparison.Ordinal),
            FileOps.Utf8NoBom,
            ct);
        var (mutExit, mutDoc) = await RunVerifierAsync(verifierDll, unityDir, realContract, mutatedPath, null, ct);
        using (mutDoc)
        {
            Assert.Equal(1, mutExit);
            Assert.False(mutDoc.RootElement.GetProperty("passed").GetBoolean());
            var v0 = mutDoc.RootElement.GetProperty("variants")[0];
            Assert.False(v0.GetProperty("warpOk").GetBoolean());
            Assert.True(v0.GetProperty("warpMae").GetDouble() > 0.05);
        }

        // 4. Missing property -> FAIL in globalErrors
        var noPropPath = Path.Combine(_temp, "noprop.shader");
        await File.WriteAllTextAsync(
            noPropPath,
            refShader.Replace("_Color (\"Tint\", Color) = (1, 1, 1, 1)", "", StringComparison.Ordinal),
            FileOps.Utf8NoBom,
            ct);
        var (noPropExit, noPropDoc) = await RunVerifierAsync(verifierDll, unityDir, realContract, noPropPath, null, ct);
        using (noPropDoc)
        {
            Assert.Equal(1, noPropExit);
            Assert.False(noPropDoc.RootElement.GetProperty("passed").GetBoolean());
            var globalErrs = noPropDoc.RootElement.GetProperty("globalErrors")
                .EnumerateArray()
                .Select(e => e.GetString() ?? "")
                .ToList();
            Assert.Contains(globalErrs, e => e.Contains("Missing Properties entry: '_Color'", StringComparison.Ordinal));
        }

        // 5. Broken VS -> PS linkage -> FAIL with LINKAGE error
        var brokenLinkPath = Path.Combine(_temp, "broken_link.shader");
        await File.WriteAllTextAsync(
            brokenLinkPath,
            refShader.Replace(
                "fixed4 frag(v2f i) : SV_Target",
                "struct ps_in { float4 pos : SV_POSITION; float2 uv : TEXCOORD1; };\nfixed4 frag(ps_in i) : SV_Target",
                StringComparison.Ordinal),
            FileOps.Utf8NoBom,
            ct);
        var (linkExit, linkDoc) = await RunVerifierAsync(verifierDll, unityDir, realContract, brokenLinkPath, null, ct);
        using (linkDoc)
        {
            Assert.Equal(1, linkExit);
            Assert.False(linkDoc.RootElement.GetProperty("passed").GetBoolean());
            var errs = linkDoc.RootElement.GetProperty("variants")[0].GetProperty("errors")
                .EnumerateArray()
                .Select(e => e.GetString() ?? "")
                .ToList();
            Assert.Contains(errs, e => e.Contains("LINKAGE:", StringComparison.Ordinal));
        }
    }

    [Fact]
    public async Task VerifiesIntUniformArrayIndexingWithFloatPropertyAndStrippedRdef()
    {
        var ct = TestContext.Current.CancellationToken;
        var unityDir = TryResolveUnityDir();
        Assert.SkipUnless(unityDir is not null, "No Unity Editor configured in game.local.yaml.");

        var verifierDll = typeof(ShaderVerificationRunner).Assembly.Location;
        Assert.True(File.Exists(verifierDll), $"Missing Sfm.ShaderVerifier.dll at '{verifierDll}'.");

        const string refShader = """
            Shader "SfmTest/IntFaceLookup"
            {
                Properties
                {
                    _Face ("Face", Float) = 0
                    _Invert ("Invert", Float) = 0
                }
                SubShader
                {
                    Pass
                    {
                        CGPROGRAM
                        #pragma vertex vert
                        #pragma fragment frag
                        #include "UnityCG.cginc"

                        int _Face;
                        int _Invert;

                        struct appdata
                        {
                            float4 vertex : POSITION;
                            float2 uv : TEXCOORD0;
                        };

                        struct v2f
                        {
                            float4 pos : SV_POSITION;
                            float3 col : TEXCOORD0;
                        };

                        v2f vert(appdata v)
                        {
                            v2f o;
                            o.pos = UnityObjectToClipPos(v.vertex);

                            float3 palette[6];
                            palette[0] = float3(0.9, 0.2, 0.1);
                            palette[1] = float3(0.1, 0.8, 0.2);
                            palette[2] = float3(0.2, 0.3, 0.9);
                            palette[3] = float3(0.8, 0.7, 0.1);
                            palette[4] = float3(0.7, 0.2, 0.8);
                            palette[5] = float3(0.1, 0.7, 0.8);

                            int f = _Face;
                            // Sentinel value if _Face receives raw float bits (e.g. 0x3F051EB8 = 1057300152) instead of a bounded int.
                            o.col = (f >= 0 && f < 6) ? palette[f] : float3(-1.0, -1.0, -1.0);
                            return o;
                        }

                        fixed4 frag(v2f i) : SV_Target
                        {
                            clip(i.col.r);
                            float3 c = (_Invert != 0) ? (1.0 - i.col) : i.col;
                            return fixed4(c, 1.0);
                        }
                        ENDCG
                    }
                }
            }
            """;

        var refShaderPath = Path.Combine(_temp, "int_face.shader");
        await File.WriteAllTextAsync(refShaderPath, refShader, FileOps.Utf8NoBom, ct);

        var dummyDxbc = Path.Combine(_temp, "dummy_int.dxbc");
        await File.WriteAllBytesAsync(dummyDxbc, [0, 0, 0, 0], ct);
        var goldenDir = Path.Combine(_temp, "golden_int");
        Directory.CreateDirectory(goldenDir);

        var bootstrapContract = Path.Combine(_temp, "bootstrap_int.contract.json");
        await WriteContractAsync(
            bootstrapContract,
            dummyDxbc,
            dummyDxbc,
            vsParamsJson: "{}",
            psParamsJson: "{}",
            ct,
            shaderName: "SfmTest/IntFaceLookup",
            properties:
            [
                new JsonObject { ["name"] = "_Face", ["type"] = 2, ["def"] = new JsonArray(0) },
                new JsonObject { ["name"] = "_Invert", ["type"] = 2, ["def"] = new JsonArray(0) },
            ]);

        _ = await RunVerifierAsync(verifierDll, unityDir, bootstrapContract, refShaderPath, goldenDir, ct);

        var goldenVsDxbc = Path.Combine(goldenDir, "p0_vs_base.dxbc");
        var goldenPsDxbc = Path.Combine(goldenDir, "p0_ps_base.dxbc");
        var goldenVsBindings = Path.Combine(goldenDir, "p0_vs_base.bindings.json");
        var goldenPsBindings = Path.Combine(goldenDir, "p0_ps_base.bindings.json");
        Assert.True(File.Exists(goldenVsDxbc), "Bootstrap compile failed to produce golden VS DXBC.");
        Assert.True(File.Exists(goldenPsDxbc), "Bootstrap compile failed to produce golden PS DXBC.");
        Assert.Equal(-1, (await File.ReadAllBytesAsync(goldenVsDxbc, ct)).AsSpan().IndexOf("RDEF"u8));

        var realContract = Path.Combine(_temp, "real_int.contract.json");
        await WriteContractAsync(
            realContract,
            goldenVsDxbc,
            goldenPsDxbc,
            await File.ReadAllTextAsync(goldenVsBindings, Encoding.UTF8, ct),
            await File.ReadAllTextAsync(goldenPsBindings, Encoding.UTF8, ct),
            ct,
            shaderName: "SfmTest/IntFaceLookup",
            properties:
            [
                new JsonObject { ["name"] = "_Face", ["type"] = 2, ["def"] = new JsonArray(0) },
                new JsonObject { ["name"] = "_Invert", ["type"] = 2, ["def"] = new JsonArray(0) },
            ]);

        // 1. Identical shader must receive valid bounded integer _Face in [0..5] (not float bits -> 0 active pixels).
        var (passExit, passDoc) = await RunVerifierAsync(verifierDll, unityDir, realContract, refShaderPath, null, ct);
        using (passDoc)
        {
            Assert.Equal(0, passExit);
            Assert.True(passDoc.RootElement.GetProperty("passed").GetBoolean());
            var v0 = passDoc.RootElement.GetProperty("variants")[0];
            Assert.True(v0.GetProperty("warpOk").GetBoolean());
            Assert.Equal("default", v0.GetProperty("warpProbeMode").GetString());
            Assert.Equal(0.0, v0.GetProperty("warpMae").GetDouble());
            Assert.True(v0.GetProperty("warpActivePixelsOrig").GetInt32() > 100);
            Assert.True(v0.GetProperty("warpActivePixelsNew").GetInt32() > 100);
        }

        // 2. Mutating the palette index lookup must fail on WARP (proving bounded int _Face is genuinely exercised).
        var mutatedPath = Path.Combine(_temp, "int_face_mutated.shader");
        await File.WriteAllTextAsync(
            mutatedPath,
            refShader.Replace("palette[f]", "palette[(f + 1) % 6]", StringComparison.Ordinal),
            FileOps.Utf8NoBom,
            ct);
        var (mutExit, mutDoc) = await RunVerifierAsync(verifierDll, unityDir, realContract, mutatedPath, null, ct);
        using (mutDoc)
        {
            Assert.Equal(1, mutExit);
            Assert.False(mutDoc.RootElement.GetProperty("passed").GetBoolean());
            var v0 = mutDoc.RootElement.GetProperty("variants")[0];
            Assert.False(v0.GetProperty("warpOk").GetBoolean());
            Assert.True(v0.GetProperty("warpMae").GetDouble() > 0.05);
        }
    }

    private static string? TryResolveUnityDir()
    {
        try
        {
            var cfgService = new RepoConfigService(new RepoManager());
            var root = cfgService.FindRepoRoot(AppContext.BaseDirectory);
            var cfg = cfgService.Load(root);
            if (!cfg.TryBind<string>("unityProject.unityExe", out var unityExe) || string.IsNullOrWhiteSpace(unityExe))
                return null;

            var editorDir = Path.GetDirectoryName(unityExe);
            var rootDir = string.IsNullOrEmpty(editorDir) ? null : Path.GetDirectoryName(editorDir);
            return string.IsNullOrEmpty(rootDir) ? unityExe : rootDir;
        }
        catch (ConfigUsageException)
        {
            return null;
        }
    }

    private static async Task WriteContractAsync(
        string contractPath,
        string vsDxbcPath,
        string psDxbcPath,
        string vsParamsJson,
        string psParamsJson,
        CancellationToken ct,
        string shaderName = "SfmTest/MinimalColor",
        JsonNode[]? properties = null)
    {
        var winVs = await ToWinPathAsync(vsDxbcPath, ct);
        var winPs = await ToWinPathAsync(psDxbcPath, ct);

        var propArray = properties is not null
            ? new JsonArray(properties)
            : new JsonArray
            {
                new JsonObject
                {
                    ["name"] = "_Color",
                    ["type"] = 0,
                    ["def"] = new JsonArray(1, 1, 1, 1),
                },
            };

        var contract = new JsonObject
        {
            ["name"] = shaderName,
            ["properties"] = propArray,
            ["passes"] = new JsonArray
            {
                new JsonObject
                {
                    ["index"] = 0,
                    ["type"] = "Normal",
                    ["tags"] = new JsonObject(),
                    ["variants"] = new JsonArray
                    {
                        new JsonObject
                        {
                            ["tag"] = "base",
                            ["keywords"] = new JsonArray(),
                            ["vsDxbc"] = winVs,
                            ["psDxbc"] = winPs,
                            ["vsParams"] = JsonNode.Parse(vsParamsJson),
                            ["psParams"] = JsonNode.Parse(psParamsJson),
                        },
                    },
                },
            },
        };

        await File.WriteAllTextAsync(contractPath, contract.ToJsonString(), FileOps.Utf8NoBom, ct);
    }

    private async Task<(int ExitCode, JsonDocument Report)> RunVerifierAsync(
        string verifierDll,
        string unityDir,
        string contractPath,
        string shaderPath,
        string? dumpDxbcDir,
        CancellationToken ct)
    {
        var outPath = Path.Combine(_temp, $"result-{Guid.NewGuid():N}.json");
        var args = new List<string>
        {
            await ToWinPathAsync(verifierDll, ct),
            "--unity", await ToWinPathAsync(unityDir, ct),
            "--contract", await ToWinPathAsync(contractPath, ct),
            "--shader", await ToWinPathAsync(shaderPath, ct),
            "--out", await ToWinPathAsync(outPath, ct),
        };
        if (dumpDxbcDir is not null)
        {
            args.Add("--dump-dxbc-dir");
            args.Add(await ToWinPathAsync(dumpDxbcDir, ct));
        }

        var runResult = OperatingSystem.IsLinux()
            ? await WslInterop.RunWindowsExeAsync(
                "dotnet.exe",
                args,
                timeout: TimeSpan.FromSeconds(60),
                validation: CommandResultValidation.None,
                cancellationToken: ct)
            : await WslInterop.RunExeAsync(
                "dotnet",
                args,
                isWindowsExe: false,
                timeout: TimeSpan.FromSeconds(60),
                validation: CommandResultValidation.None,
                cancellationToken: ct);

        Assert.True(File.Exists(outPath), $"Verifier produced no JSON (exit={runResult.ExitCode}): {runResult.StandardError}");
        var json = await File.ReadAllTextAsync(outPath, Encoding.UTF8, ct);
        return (runResult.ExitCode, JsonDocument.Parse(json));
    }

    private static async Task<string> ToWinPathAsync(string path, CancellationToken ct)
    {
        if (OperatingSystem.IsLinux() && !WslInterop.IsWindowsPath(path))
            return await WslInterop.ToWindowsPathAsync(Path.GetFullPath(path), ct);

        if (OperatingSystem.IsWindows())
        {
            var slashPath = path.Replace('\\', '/');
            if (slashPath.Length > 6 &&
                slashPath.StartsWith("/mnt/", StringComparison.OrdinalIgnoreCase) &&
                char.IsAsciiLetter(slashPath[5]) &&
                slashPath[6] == '/')
            {
                return $"{char.ToUpperInvariant(slashPath[5])}:\\{slashPath[7..].Replace('/', '\\')}";
            }
        }

        return path;
    }
}
