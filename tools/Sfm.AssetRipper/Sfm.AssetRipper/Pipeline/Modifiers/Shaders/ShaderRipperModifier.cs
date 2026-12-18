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
using ShaderRipper;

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

    public ShaderRipperModifier(ILogger<ShaderRipperModifier> logger)
    {
        _logger = logger;
    }

    public string Name => "shader-ripper";

    public bool IsEnabled(RipperPipelineContext context) => context.ExportUnityProject;

    public void ConfigureProcessors(List<IAssetProcessor> processors, RipperPipelineContext context)
    {
        var state = new ShaderDecompileState();
        context.SetState(state);
        processors.Add(new ShaderPreDisassemblyProcessor(state, context, _logger));
    }

    public void ConfigureExporters(ProjectExporter projectExporter, RipperPipelineContext context)
    {
        var state = context.GetState<ShaderDecompileState>();
        if (state is null)
            return;

        if (OperatingSystem.IsLinux())
        {
            ShaderDecompiler.CustomDxbcDisassembler = container =>
            {
                var hash = ComputeSha256Hex(container);
                return state.DxbcDisassembly.TryGetValue(hash, out var asm) ? asm : null;
            };
        }

        projectExporter.OverrideExporter<IShader>(new ShaderRipperAssetExporter(state, context, _logger));
        projectExporter.OverrideExporter<IShader>(new SimpleShaderExporter());
    }

    public void ConfigurePostExporters(List<IPostExporter> postExporters, RipperPipelineContext context)
    {
        var state = context.GetState<ShaderDecompileState>();
        if (state is null)
            return;

        postExporters.Add(new ShaderDecompileCleanupPostExporter(state));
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

    private sealed class ShaderDecompileState
    {
        public Dictionary<IShader, ShaderModel> Models { get; } = new(ReferenceEqualityComparer.Instance);
        public Dictionary<string, string> DxbcDisassembly { get; set; } = new(StringComparer.Ordinal);
    }

    private sealed class ShaderPreDisassemblyProcessor : IAssetProcessor
    {
        private readonly ShaderDecompileState _state;
        private readonly RipperPipelineContext _context;
        private readonly ILogger _logger;

        public ShaderPreDisassemblyProcessor(
            ShaderDecompileState state,
            RipperPipelineContext context,
            ILogger logger)
        {
            _state = state;
            _context = context;
            _logger = logger;
        }

        public void Process(GameData gameData)
        {
            var uniqueBlobs = new Dictionary<string, byte[]>(StringComparer.Ordinal);
            var totalContainers = 0;

            foreach (var asset in gameData.GameBundle.FetchAssets())
            {
                if (asset is not IShader shader || HasDecompiledShaderText(shader))
                    continue;

                var model = ShaderModelBridge.TryBuild(shader);
                if (model is null)
                    continue;

                _state.Models[shader] = model;
                if (!OperatingSystem.IsLinux())
                    continue;

                foreach (var container in ShaderDecompiler.ExtractDxbcContainers(model))
                {
                    totalContainers++;
                    var hash = ComputeSha256Hex(container);
                    uniqueBlobs.TryAdd(hash, container);
                }
            }

            if (!OperatingSystem.IsLinux() || uniqueBlobs.Count == 0)
                return;

            _logger.LogInformation(
                "Pre-disassembling {Unique} unique DXBC containers ({Total} total across {Shaders} shaders) via Windows d3dcompiler_47.dll...",
                uniqueBlobs.Count,
                totalContainers,
                _state.Models.Count);

            _state.DxbcDisassembly = WindowsD3DDisassembler.DisassembleBatch(uniqueBlobs, _logger);
            _context.SetMetric("dxbcUniqueDisassembled", _state.DxbcDisassembly.Count);
        }
    }

    private sealed class ShaderRipperAssetExporter : ShaderExporterBase
    {
        private readonly ShaderDecompileState _state;
        private readonly RipperPipelineContext _context;
        private readonly ILogger _logger;
        private readonly DummyShaderTextExporter _fallback = new();

        public ShaderRipperAssetExporter(
            ShaderDecompileState state,
            RipperPipelineContext context,
            ILogger logger)
        {
            _state = state;
            _context = context;
            _logger = logger;
        }

        public override bool Export(IExportContainer container, IUnityObjectBase asset, string path, FileSystem fileSystem)
        {
            if (asset is not IShader shader)
                return false;

            if (_state.Models.TryGetValue(shader, out var model) || (model = ShaderModelBridge.TryBuild(shader)) is not null)
            {
                try
                {
                    var result = ShaderDecompiler.Translate(model);
                    if (result.Ok && !string.IsNullOrEmpty(result.ShaderLab))
                    {
                        using var stream = fileSystem.File.Create(path);
                        using var writer = new StreamWriter(stream, FileOps.Utf8NoBom);
                        writer.Write(result.ShaderLab);

                        _context.IncrementCounter("shadersDecompiled");
                        if (result.Translated > 0)
                            _context.IncrementCounter("shaderProgramsTranslated", result.Translated);
                        return true;
                    }

                    if (result.Notes.Count > 0)
                    {
                        _logger.LogDebug(
                            "ShaderRipper declined {Shader}, falling back to dummy exporter: {Notes}",
                            model.Name,
                            string.Join("; ", result.Notes));
                    }
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(
                        "ShaderRipper failed on {Shader}, falling back to dummy exporter: {Message}",
                        model.Name,
                        ex.Message);
                }
            }

            _context.IncrementCounter("shadersFallback");
            return _fallback.Export(container, asset, path, fileSystem);
        }
    }

    private sealed class ShaderDecompileCleanupPostExporter : IPostExporter
    {
        private readonly ShaderDecompileState _state;

        public ShaderDecompileCleanupPostExporter(ShaderDecompileState state)
        {
            _state = state;
        }

        public void DoPostExport(GameData gameData, FullConfiguration settings, FileSystem fileSystem)
        {
            ShaderDecompiler.CustomDxbcDisassembler = null;
            _state.Models.Clear();
            _state.DxbcDisassembly.Clear();
        }
    }
}
