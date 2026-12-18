using System.Security.Cryptography;
using AssetRipper.Assets;
using AssetRipper.Export.Configuration;
using AssetRipper.Export.UnityProjects;
using AssetRipper.Export.UnityProjects.Shaders;
using AssetRipper.IO.Files;
using AssetRipper.Processing;
using AssetRipper.SourceGenerated.Classes.ClassID_48;
using Microsoft.Extensions.Logging;
using Sfm.Common.Services;
using ShaderRipper.Data;
using ShaderRipper.Game;
using RipperShader = ShaderRipper.Data.Shader;

namespace Sfm.AssetRipper.Pipeline.Modifiers.Shaders;

/// <summary>
/// Decompiles Unity <see cref="IShader"/> assets using ShaderRipper.
/// On Linux/WSL2, pre-disassembles all unique non-DXIL DXBC containers in one
/// batch via Windows <c>d3dcompiler_47.dll</c> before export begins, avoiding
/// managed DXDecompiler thread-safety and literal-formatting bugs.
/// </summary>
internal sealed class ShaderRipperModifier : IRipperPipelineModifier
{
    private readonly ILogger<ShaderRipperModifier> _logger;
    private readonly Dictionary<IShader, RipperShader> _shaders = new(ReferenceEqualityComparer.Instance);
    private Dictionary<string, string> _dxbcDisassembly = new(StringComparer.Ordinal);
    private int _decompiledCount;
    private int _translatedProgramCount;
    private int _fallbackCount;

    public ShaderRipperModifier(ILogger<ShaderRipperModifier> logger)
    {
        _logger = logger;
    }

    public string Name => "shader-ripper";

    public bool IsEnabled(RipperPipelineContext context) =>
        !string.IsNullOrWhiteSpace(context.Options.UnityProjectDir);

    public void OnExportStarting(RipperPipelineContext context)
    {
        _decompiledCount = 0;
        _translatedProgramCount = 0;
        _fallbackCount = 0;
    }

    public void ConfigureProcessors(List<IAssetProcessor> processors, RipperPipelineContext context) =>
        processors.Add(new ShaderPreDisassemblyProcessor(this));

    public void ConfigureExporters(ProjectExporter projectExporter, RipperPipelineContext context)
    {
        if (OperatingSystem.IsLinux() && _dxbcDisassembly.Count > 0)
        {
            var lookup = _dxbcDisassembly;
            BlobTool.CustomDxbcDisassembler = container =>
            {
                var hash = ComputeSha256Hex(container);
                return lookup.TryGetValue(hash, out var asm) ? asm : null;
            };
        }

        projectExporter.OverrideExporter<IShader>(new ShaderRipperAssetExporter(this));
        projectExporter.OverrideExporter<IShader>(new SimpleShaderExporter());
    }

    public void ConfigurePostExporters(List<IPostExporter> postExporters, RipperPipelineContext context) =>
        postExporters.Add(new ShaderDecompileSummaryPostExporter(this));

    public void OnExportFinished()
    {
        BlobTool.CustomDxbcDisassembler = null;
        _shaders.Clear();
        _dxbcDisassembly.Clear();
    }

    private static string ComputeSha256Hex(byte[] bytes) =>
        Convert.ToHexString(SHA256.HashData(bytes));

    private static bool HasDecompiledShaderText(IShader shader)
    {
        if (!shader.Has_Script())
            return false;

        var text = shader.Script.String;
        return !string.IsNullOrEmpty(text)
               && !text.Contains("Program", StringComparison.Ordinal)
               && !text.Contains("SubProgram", StringComparison.Ordinal);
    }

    private sealed class ShaderPreDisassemblyProcessor : IAssetProcessor
    {
        private readonly ShaderRipperModifier _owner;

        public ShaderPreDisassemblyProcessor(ShaderRipperModifier owner)
        {
            _owner = owner;
        }

        public void Process(GameData gameData)
        {
            var uniqueBlobs = new Dictionary<string, byte[]>(StringComparer.Ordinal);
            var totalContainers = 0;

            foreach (var asset in gameData.GameBundle.FetchAssets())
            {
                if (asset is not IShader shader || HasDecompiledShaderText(shader))
                    continue;

                var mapped = ShaderModelBridge.TryBuild(shader);
                if (mapped is null)
                    continue;

                _owner._shaders[shader] = mapped;
                if (!OperatingSystem.IsLinux())
                    continue;

                foreach (var container in ShaderModelBridge.ExtractDxbcContainers(mapped))
                {
                    totalContainers++;
                    var hash = ComputeSha256Hex(container);
                    uniqueBlobs.TryAdd(hash, container);
                }
            }

            if (!OperatingSystem.IsLinux() || uniqueBlobs.Count == 0)
                return;

            _owner._logger.LogInformation(
                "Pre-disassembling {Unique} unique DXBC containers ({Total} total across {Shaders} shaders) via Windows d3dcompiler_47.dll...",
                uniqueBlobs.Count,
                totalContainers,
                _owner._shaders.Count);

            try
            {
                _owner._dxbcDisassembly = WindowsD3DDisassembler.DisassembleBatch(uniqueBlobs, _owner._logger);
            }
            catch (Exception ex)
            {
                _owner._dxbcDisassembly = new Dictionary<string, string>(StringComparer.Ordinal);
                _owner._logger.LogWarning(
                    "Windows d3dcompiler_47.dll batch disassembly unavailable ({Message}); falling back to managed DXDecompiler",
                    ex.Message);
            }
        }
    }

    private sealed class ShaderRipperAssetExporter : ShaderExporterBase
    {
        private readonly ShaderRipperModifier _owner;
        private readonly DummyShaderTextExporter _fallback = new();

        public ShaderRipperAssetExporter(ShaderRipperModifier owner)
        {
            _owner = owner;
        }

        public override bool Export(IExportContainer container, IUnityObjectBase asset, string path, FileSystem fileSystem)
        {
            if (asset is not IShader shader)
                return false;

            if (_owner._shaders.TryGetValue(shader, out var mapped) || (mapped = ShaderModelBridge.TryBuild(shader)) is not null)
            {
                try
                {
                    var stats = new GameExport.Stats();
                    var shaderLab = GameExport.TranslateOne(mapped, mapped.Name, stats);
                    if (!string.IsNullOrEmpty(shaderLab))
                    {
                        using var stream = fileSystem.File.Create(path);
                        using var writer = new StreamWriter(stream, FileOps.Utf8NoBom);
                        writer.Write(shaderLab);

                        Interlocked.Increment(ref _owner._decompiledCount);
                        if (stats.Translated > 0)
                            Interlocked.Add(ref _owner._translatedProgramCount, stats.Translated);
                        return true;
                    }

                    if (stats.Notes.Count > 0)
                    {
                        _owner._logger.LogDebug(
                            "ShaderRipper declined {Shader}, falling back to dummy exporter: {Notes}",
                            mapped.Name,
                            string.Join("; ", stats.Notes));
                    }
                }
                catch (Exception ex)
                {
                    _owner._logger.LogWarning(
                        "ShaderRipper failed on {Shader}, falling back to dummy exporter: {Message}",
                        mapped.Name,
                        ex.Message);
                }
            }

            Interlocked.Increment(ref _owner._fallbackCount);
            return _fallback.Export(container, asset, path, fileSystem);
        }
    }

    private sealed class ShaderDecompileSummaryPostExporter : IPostExporter
    {
        private readonly ShaderRipperModifier _owner;

        public ShaderDecompileSummaryPostExporter(ShaderRipperModifier owner)
        {
            _owner = owner;
        }

        public void DoPostExport(GameData gameData, FullConfiguration settings, FileSystem fileSystem)
        {
            if (_owner._decompiledCount > 0 || _owner._fallbackCount > 0)
            {
                _owner._logger.LogInformation(
                    "ShaderRipper exported {Decompiled} shader(s) ({Programs} program(s) translated, {Fallback} dummy fallback(s))",
                    _owner._decompiledCount,
                    _owner._translatedProgramCount,
                    _owner._fallbackCount);
            }
        }
    }
}
