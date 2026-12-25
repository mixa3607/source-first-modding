using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Sfm.Common.Models;
using Sfm.Common.Services;
using Sfm.ShaderVerifier.Validation;
using Sfm.ShaderVerifier.Validation.ShaderLab;
using Sfm.UnityShaderCompiler;

namespace Sfm.ShaderVerifier.Tests;

internal sealed record BuiltGraphicsContract(
    string? ContractPath,
    bool BoundNHxRoughness,
    IReadOnlyList<string> Errors);

internal sealed record BuiltComputeContract(
    string? ContractPath,
    IReadOnlyList<string> Errors);

internal static class UnityCorpusContractBuilder
{
    private static readonly JsonSerializerOptions JsonWriteOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true,
    };

    private static readonly Regex ShaderNameRegex = new(
        @"^\s*Shader\s+""([^""]+)""",
        RegexOptions.Multiline | RegexOptions.Compiled);

    private static readonly Regex PropLineRegex = new(
        @"^\s*([A-Za-z_][A-Za-z0-9_]*)\s*\(\s*""[^""]*""\s*,\s*([A-Za-z0-9_]+)(?:\s*\(\s*([^)]+)\s*\))?\s*\)\s*=\s*(.+?)\s*$",
        RegexOptions.Multiline | RegexOptions.Compiled);

    private static readonly Regex UnityPassDefineRegex = new(
        @"\bUNITY_PASS_([A-Z0-9_]+)\b",
        RegexOptions.Compiled);

    private static readonly Regex NumberRegex = new(
        @"[-+]?(?:\d+\.?\d*|\.\d+)",
        RegexOptions.Compiled);

    public static BuiltGraphicsContract BuildGraphicsContract(
        string caseId,
        UscGraphicsTier graphicsTier,
        string shaderPath,
        string caseDir,
        UnityShaderCompilerClient usc)
    {
        var source = File.ReadAllText(shaderPath, Encoding.UTF8);
        var includeBaseDir = Path.GetDirectoryName(shaderPath)!;
        var relFile = Path.GetFileName(shaderPath);

        var pp = usc.Preprocess(source, includeBaseDir, relFile);
        var hardPpErrs = pp.Errors
            .Where(e => e.Level >= (int)UscErrorSeverity.Error)
            .Select(e => $"L{e.Line}: {e.Message}")
            .ToList();

        if (!pp.Ok || hardPpErrs.Count > 0 || pp.Snippets.Count == 0)
        {
            var errs = hardPpErrs.Count > 0
                ? hardPpErrs
                : [$"Preprocess returned ok={pp.Ok}, snippets={pp.Snippets.Count}"];
            return new BuiltGraphicsContract(ContractPath: null, BoundNHxRoughness: false, errs);
        }

        var shaderNameMatch = ShaderNameRegex.Match(ShaderLabLexer.StripComments(source));
        var shaderName = shaderNameMatch.Success ? shaderNameMatch.Groups[1].Value : $"Corpus/{caseId}";
        var props = ParseProperties(source);

        var contractPasses = new List<ShaderContractPass>();
        var compileErrors = new List<string>();
        var boundNHxRoughness = false;

        for (var snipIdx = 0; snipIdx < pp.Snippets.Count; snipIdx++)
        {
            var snip = pp.Snippets[snipIdx];
            var lightMode = DetectSurfaceLightMode(snip.Text);
            var tags = new Dictionary<string, string>(StringComparer.Ordinal);
            if (lightMode is not null)
                tags["LIGHTMODE"] = lightMode;

            var contractVariants = new List<ShaderContractVariant>();
            foreach (var (tag, baseKeywords) in GetGraphicsVariantsForPass(caseId, lightMode))
            {
                var compileKeywords = new List<string>(baseKeywords);
                if (lightMode is not null)
                {
                    var lmDefine = "UNITY_PASS_" + lightMode.ToUpperInvariant();
                    if (!compileKeywords.Contains(lmDefine, StringComparer.Ordinal))
                        compileKeywords.Add(lmDefine);
                }

                var hasHs = snip.ProgramMask != 0 && snip.HasStage(UscShaderStage.Hull);
                var hasDs = snip.ProgramMask != 0 && snip.HasStage(UscShaderStage.Domain);
                var hasGs = snip.ProgramMask != 0 && snip.HasStage(UscShaderStage.Geometry);

                var vsRes = usc.CompileSnippet(snip, UscShaderStage.Vertex, compileKeywords, includeBaseDir, relFile, graphicsTier: graphicsTier);
                var psRes = usc.CompileSnippet(snip, UscShaderStage.Fragment, compileKeywords, includeBaseDir, relFile, graphicsTier: graphicsTier);
                var hsRes = hasHs ? usc.CompileSnippet(snip, UscShaderStage.Hull, compileKeywords, includeBaseDir, relFile, graphicsTier: graphicsTier) : null;
                var dsRes = hasDs ? usc.CompileSnippet(snip, UscShaderStage.Domain, compileKeywords, includeBaseDir, relFile, graphicsTier: graphicsTier) : null;
                var gsRes = hasGs ? usc.CompileSnippet(snip, UscShaderStage.Geometry, compileKeywords, includeBaseDir, relFile, graphicsTier: graphicsTier) : null;

                RecordStageCompileError(compileErrors, snipIdx, tag, "VS", vsRes);
                RecordStageCompileError(compileErrors, snipIdx, tag, "PS", psRes);
                if (hsRes is not null)
                    RecordStageCompileError(compileErrors, snipIdx, tag, "HS", hsRes);
                if (dsRes is not null)
                    RecordStageCompileError(compileErrors, snipIdx, tag, "DS", dsRes);
                if (gsRes is not null)
                    RecordStageCompileError(compileErrors, snipIdx, tag, "GS", gsRes);

                if (compileErrors.Count > 0)
                    continue;

                if (psRes.Bindings.Textures.Any(t => t.Name.Equals("unity_NHxRoughness", StringComparison.OrdinalIgnoreCase)))
                    boundNHxRoughness = true;

                contractVariants.Add(new ShaderContractVariant(
                    Tag: tag,
                    Keywords: [.. baseKeywords],
                    VsDxbc: WriteDxbc(caseDir, $"p{snipIdx}_vs_{tag}.dxbc", vsRes.Dxbc),
                    PsDxbc: WriteDxbc(caseDir, $"p{snipIdx}_ps_{tag}.dxbc", psRes.Dxbc),
                    VsParams: ToContractParams(vsRes.Bindings),
                    PsParams: ToContractParams(psRes.Bindings),
                    GsDxbc: gsRes is not null ? WriteDxbc(caseDir, $"p{snipIdx}_gs_{tag}.dxbc", gsRes.Dxbc) : null,
                    GsParams: gsRes is not null ? ToContractParams(gsRes.Bindings) : null,
                    HsDxbc: hsRes is not null ? WriteDxbc(caseDir, $"p{snipIdx}_hs_{tag}.dxbc", hsRes.Dxbc) : null,
                    HsParams: hsRes is not null ? ToContractParams(hsRes.Bindings) : null,
                    DsDxbc: dsRes is not null ? WriteDxbc(caseDir, $"p{snipIdx}_ds_{tag}.dxbc", dsRes.Dxbc) : null,
                    DsParams: dsRes is not null ? ToContractParams(dsRes.Bindings) : null));
            }

            contractPasses.Add(new ShaderContractPass(snipIdx, "Normal", null, tags, contractVariants));
        }

        if (compileErrors.Count > 0)
            return new BuiltGraphicsContract(ContractPath: null, boundNHxRoughness, compileErrors);

        var contract = new ShaderContractDocument(shaderName, props, contractPasses);
        var contractPath = Path.Combine(caseDir, "contract.json");
        File.WriteAllText(contractPath, JsonSerializer.Serialize(contract, JsonWriteOptions), FileOps.Utf8NoBom);
        return new BuiltGraphicsContract(contractPath, boundNHxRoughness, []);
    }

    public static BuiltComputeContract BuildComputeContract(
        string caseId,
        string computePath,
        string caseDir,
        UnityShaderCompilerClient usc)
    {
        var source = File.ReadAllText(computePath, Encoding.UTF8);
        var relFile = Path.GetFileName(computePath);

        var pp = usc.PreprocessCompute(source, computePath, UscPlatform.D3D11, UscGraphicsTier.Tier3);
        var hardPpErrs = pp.Errors
            .Where(e => e.Level >= (int)UscErrorSeverity.Error)
            .Select(e => $"L{e.Line}: {e.Message}")
            .ToList();

        if (!pp.Ok || hardPpErrs.Count > 0 || pp.Kernels.Count == 0)
        {
            var errs = hardPpErrs.Count > 0
                ? hardPpErrs
                : [$"PreprocessCompute returned ok={pp.Ok}, kernels={pp.Kernels.Count}"];
            return new BuiltComputeContract(ContractPath: null, errs);
        }

        var compileSource = string.IsNullOrEmpty(pp.PreprocessedSource) ? source : pp.PreprocessedSource;
        var contractKernels = new List<ComputeContractKernel>();
        var compileErrors = new List<string>();

        foreach (var k in pp.Kernels)
        {
            var kwVariants = caseId == "C06_MultiCompile_Keywords"
                ? new (string Tag, string[] Kws)[] { ("base", []), ("mode_b", ["MODE_B"]) }
                : new (string Tag, string[] Kws)[] { ("base", []) };

            foreach (var (tag, kws) in kwVariants)
            {
                var reqs = pp.ResolveRequirements(kws);
                var csRes = usc.CompileComputeKernel(
                    compileSource,
                    k.Name,
                    kws,
                    fileName: relFile,
                    kernelMacros: k.Macros,
                    platform: UscPlatform.D3D11,
                    buildPlatform: UscPlatform.D3D11,
                    compileFlags: pp.CompileFlags,
                    requirements: reqs,
                    forceDxc: pp.ForceDxc,
                    forceFxc: pp.ForceFxc,
                    graphicsTier: UscGraphicsTier.Tier3);

                if (!csRes.Ok || csRes.Dxbc.Length == 0)
                {
                    compileErrors.Add($"{k.Name}/{tag} CS compile failed: {string.Join("; ", csRes.Errors)}");
                    continue;
                }

                var dxbcFile = WriteDxbc(caseDir, $"cs_{k.Name}_{tag}.dxbc", csRes.Dxbc);
                var effectiveBindings = HasAnyBindings(csRes.Bindings)
                    ? csRes.Bindings
                    : DxbcReflectionInspector.ExtractBindingsFromDxbc(csRes.Dxbc);

                contractKernels.Add(new ComputeContractKernel(
                    Name: k.Name,
                    Tag: tag,
                    Keywords: [.. kws],
                    CsDxbc: dxbcFile,
                    CsParams: ToContractParams(effectiveBindings)));
            }
        }

        if (compileErrors.Count > 0)
            return new BuiltComputeContract(ContractPath: null, compileErrors);

        var contract = new ComputeContractDocument(caseId, contractKernels);
        var contractPath = Path.Combine(caseDir, "contract.json");
        File.WriteAllText(contractPath, JsonSerializer.Serialize(contract, JsonWriteOptions), FileOps.Utf8NoBom);
        return new BuiltComputeContract(contractPath, []);
    }

    private static (string Tag, string[] Keywords)[] GetGraphicsVariantsForPass(string caseId, string? lightMode)
    {
        if (caseId == "01_UnlitBasic")
            return [("base", []), ("tint_fog", ["USE_TINT", "FOG_EXP2"])];

        if (lightMode is not null)
        {
            return lightMode.ToUpperInvariant() switch
            {
                "FORWARDBASE" => [("fwdbase", ["DIRECTIONAL"])],
                "FORWARDADD" => [("fwdadd", ["POINT"])],
                "DEFERRED" => [("deferred", [])],
                "META" => [("meta", [])],
                "SHADOWCASTER" => [("shadowcaster", ["SHADOWS_DEPTH"])],
                _ => [(lightMode.ToLowerInvariant(), [])],
            };
        }

        return [("base", [])];
    }

    private static string? DetectSurfaceLightMode(string snippetText)
    {
        var m = UnityPassDefineRegex.Match(snippetText);
        if (!m.Success)
            return null;

        return m.Groups[1].Value switch
        {
            "FORWARDBASE" => "ForwardBase",
            "FORWARDADD" => "ForwardAdd",
            "DEFERRED" => "Deferred",
            "META" => "Meta",
            "SHADOWCASTER" => "ShadowCaster",
            "PREPASSBASE" => "PrepassBase",
            "PREPASSFINAL" => "PrepassFinal",
            var other => other,
        };
    }

    private static List<ShaderContractProperty> ParseProperties(string source)
    {
        var block = ShaderLabLexer.ExtractPropertiesBlock(ShaderLabLexer.StripComments(source));
        var list = new List<ShaderContractProperty>();
        if (block is null)
            return list;

        foreach (Match m in PropLineRegex.Matches(block))
        {
            var name = m.Groups[1].Value;
            var typeToken = m.Groups[2].Value;
            var rangeArgs = m.Groups[3].Value;
            var defRaw = m.Groups[4].Value.Trim();

            if (typeToken.Equals("Color", StringComparison.OrdinalIgnoreCase))
                list.Add(new ShaderContractProperty(name, 0, ParseNumbers(defRaw, 4)));
            else if (typeToken.Equals("Vector", StringComparison.OrdinalIgnoreCase))
                list.Add(new ShaderContractProperty(name, 1, ParseNumbers(defRaw, 4)));
            else if (typeToken.Equals("Float", StringComparison.OrdinalIgnoreCase))
                list.Add(new ShaderContractProperty(name, 2, ParseNumbers(defRaw, 1)));
            else if (typeToken.Equals("Range", StringComparison.OrdinalIgnoreCase))
            {
                var defVal = ParseNumbers(defRaw, 1);
                var bounds = ParseNumbers(rangeArgs, 2);
                list.Add(new ShaderContractProperty(name, 3, [defVal[0], bounds[0], bounds[1]]));
            }
            else if (typeToken.Equals("Int", StringComparison.OrdinalIgnoreCase) ||
                     typeToken.Equals("Integer", StringComparison.OrdinalIgnoreCase))
            {
                list.Add(new ShaderContractProperty(name, 5, ParseNumbers(defRaw, 1)));
            }
            else
            {
                list.Add(new ShaderContractProperty(name, 4, []));
            }
        }

        return list;
    }

    private static double[] ParseNumbers(string text, int expected)
    {
        var matches = NumberRegex.Matches(text);
        var arr = new double[expected];
        for (var i = 0; i < expected && i < matches.Count; i++)
            _ = double.TryParse(matches[i].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out arr[i]);
        return arr;
    }

    private static ShaderStageParams ToContractParams(CompiledStageBindings bindings)
    {
        var cbBindings = new List<ShaderCbBinding>();
        var constantBuffers = new List<ShaderConstantBuffer>();
        foreach (var cb in bindings.ConstantBuffers.Values)
        {
            if (cb.Slot >= 0)
                cbBindings.Add(new ShaderCbBinding(cb.Name, cb.Slot));

            var fields = new List<ShaderBufferField>();
            var matrices = new List<ShaderBufferField>();
            foreach (var v in cb.Vars)
            {
                var item = new ShaderBufferField(v.Name, v.Offset, v.Rows, v.Cols, v.ArraySize, Type: v.DataType is { } dt ? (int)dt : null);
                if (v.IsMatrix)
                    matrices.Add(item);
                else
                    fields.Add(item);
            }

            constantBuffers.Add(new ShaderConstantBuffer(cb.Name, cb.Size, fields, matrices));
        }

        var textures = bindings.Textures.Select(t => new ShaderTextureBinding(t.Name, t.TSlot, t.SSlot)).ToList();
        var buffers = bindings.Buffers.Select(b => new ShaderSlotBinding(b.Name, b.Slot)).ToList();
        var uavs = bindings.Uavs.Select(u => new ShaderSlotBinding(u.Name, u.Slot)).ToList();

        return new ShaderStageParams(
            cbBindings,
            constantBuffers,
            textures,
            buffers.Count > 0 ? buffers : null,
            uavs.Count > 0 ? uavs : null);
    }

    private static bool HasAnyBindings(CompiledStageBindings bindings) =>
        bindings.ConstantBuffers.Count > 0 ||
        bindings.Textures.Count > 0 ||
        bindings.Buffers.Count > 0 ||
        bindings.Uavs.Count > 0 ||
        bindings.Samplers.Count > 0;

    private static void RecordStageCompileError(
        List<string> errors,
        int passIndex,
        string tag,
        string stageName,
        UscCompileResult result)
    {
        if (!result.Ok || result.Dxbc.Length == 0)
            errors.Add($"p{passIndex}/{tag} {stageName} compile failed: {string.Join("; ", result.Errors)}");
    }

    private static string WriteDxbc(string dir, string fileName, byte[] dxbc)
    {
        File.WriteAllBytes(Path.Combine(dir, fileName), dxbc);
        return fileName;
    }
}
