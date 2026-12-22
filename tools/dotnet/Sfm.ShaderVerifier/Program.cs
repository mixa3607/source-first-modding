using System.CommandLine;
using System.Text;
using System.Text.Json;

namespace Sfm.ShaderVerifier;

internal static class Program
{
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    private static readonly JsonSerializerOptions JsonWriteOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
    };

    public static int Main(string[] args)
    {
        var unityOpt = new Option<string>("--unity") { Description = "Unity Editor root or Editor/Data directory", Required = true };
        var contractOpt = new Option<string>("--contract") { Description = "Path to contract JSON", Required = true };
        var shaderOpt = new Option<string>("--shader") { Description = "Path to candidate .shader file", Required = true };
        var outOpt = new Option<string?>("--out") { Description = "Optional output JSON file path" };
        var projectOpt = new Option<string?>("--project") { Description = "Optional Unity project directory" };
        var colorSpaceOpt = new Option<string?>("--color-space") { Description = "Optional color space override (gamma|linear)" };
        var lightmapOpt = new Option<string?>("--lightmap-encoding") { Description = "Optional lightmap encoding override (hdr|rgbm|dldr)" };
        var dumpDxbcOpt = new Option<string?>("--dump-dxbc-dir") { Description = "Optional directory to dump compiled DXBC and bindings" };

        var root = new RootCommand("Verify a Unity .shader against original DXBC via UnityShaderCompiler and D3D11 WARP.")
        {
            unityOpt,
            contractOpt,
            shaderOpt,
            outOpt,
            projectOpt,
            colorSpaceOpt,
            lightmapOpt,
            dumpDxbcOpt,
        };

        root.SetAction(parseResult =>
        {
            var request = new ShaderVerificationRequest(
                UnityDir: parseResult.GetValue(unityOpt)!,
                ContractPath: parseResult.GetValue(contractOpt)!,
                ShaderPath: parseResult.GetValue(shaderOpt)!,
                ProjectDir: parseResult.GetValue(projectOpt),
                ColorSpace: parseResult.GetValue(colorSpaceOpt),
                LightmapEncoding: parseResult.GetValue(lightmapOpt),
                DumpDxbcDir: parseResult.GetValue(dumpDxbcOpt));

            var report = ShaderVerificationRunner.Run(request);
            var json = JsonSerializer.Serialize(report, JsonWriteOptions);
            var outPath = parseResult.GetValue(outOpt);
            if (!string.IsNullOrEmpty(outPath))
                File.WriteAllText(outPath, json, Utf8NoBom);
            else
                Console.WriteLine(json);

            return report.Passed ? 0 : 1;
        });

        return root.Parse(args).Invoke();
    }
}
