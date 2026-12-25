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
        var modeOpt = new Option<string>("--mode")
        {
            Description = "Verification mode: graphics (default) or compute",
            DefaultValueFactory = _ => "graphics",
        };
        var unityOpt = new Option<string>("--unity") { Description = "Unity Editor root or Editor/Data directory", Required = true };
        var contractOpt = new Option<string>("--contract") { Description = "Path to contract JSON", Required = true };
        var shaderOpt = new Option<string>("--shader") { Description = "Path to candidate .shader or .compute file", Required = true };
        var outOpt = new Option<string?>("--out") { Description = "Optional output JSON file path" };
        var projectOpt = new Option<string?>("--project") { Description = "Optional Unity project directory" };
        var colorSpaceOpt = new Option<string?>("--color-space") { Description = "Optional color space override (gamma|linear)" };
        var lightmapOpt = new Option<string?>("--lightmap-encoding") { Description = "Optional lightmap encoding override (hdr|rgbm|dldr)" };
        var graphicsTierOpt = new Option<int?>("--graphics-tier") { Description = "Optional graphics tier override (1|2|3)" };
        var dumpDxbcOpt = new Option<string?>("--dump-dxbc-dir") { Description = "Optional directory to dump compiled DXBC and bindings" };

        var root = new RootCommand("Verify a Unity .shader or .compute against original DXBC via UnityShaderCompiler and D3D11 WARP.")
        {
            modeOpt,
            unityOpt,
            contractOpt,
            shaderOpt,
            outOpt,
            projectOpt,
            colorSpaceOpt,
            lightmapOpt,
            graphicsTierOpt,
            dumpDxbcOpt,
        };

        root.SetAction(parseResult =>
        {
            var mode = (parseResult.GetValue(modeOpt) ?? "graphics").Trim().ToLowerInvariant();
            if (mode is not ("graphics" or "compute"))
            {
                Console.Error.WriteLine($"Invalid --mode '{mode}'. Expected 'graphics' or 'compute'.");
                return 2;
            }

            var tier = parseResult.GetValue(graphicsTierOpt);
            if (tier is not null && tier.Value is not (1 or 2 or 3))
            {
                Console.Error.WriteLine($"Invalid --graphics-tier '{tier.Value}'. Expected 1, 2, or 3.");
                return 2;
            }

            var request = new ShaderVerificationRequest(
                UnityDir: parseResult.GetValue(unityOpt)!,
                ContractPath: parseResult.GetValue(contractOpt)!,
                ShaderPath: parseResult.GetValue(shaderOpt)!,
                ProjectDir: parseResult.GetValue(projectOpt),
                ColorSpace: parseResult.GetValue(colorSpaceOpt),
                LightmapEncoding: parseResult.GetValue(lightmapOpt),
                DumpDxbcDir: parseResult.GetValue(dumpDxbcOpt),
                GraphicsTier: tier);

            var outPath = parseResult.GetValue(outOpt);
            if (mode == "compute")
            {
                var report = ComputeVerificationRunner.Run(request);
                var json = JsonSerializer.Serialize(report, JsonWriteOptions);
                WriteOutput(outPath, json);
                return report.Passed ? 0 : 1;
            }
            else
            {
                var report = ShaderVerificationRunner.Run(request);
                var json = JsonSerializer.Serialize(report, JsonWriteOptions);
                WriteOutput(outPath, json);
                return report.Passed ? 0 : 1;
            }
        });

        return root.Parse(args).Invoke();
    }

    private static void WriteOutput(string? outPath, string json)
    {
        if (!string.IsNullOrEmpty(outPath))
            File.WriteAllText(outPath, json, Utf8NoBom);
        else
            Console.WriteLine(json);
    }
}
