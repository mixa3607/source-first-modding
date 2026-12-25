using Sfm.Common.Models;

namespace Sfm.ShaderVerifier.Validation.ShaderLab;

/// <summary>
/// Parses Unity ShaderLab fixed-function render state (<c>Cull</c>, <c>ZWrite</c>, <c>ZTest</c>,
/// <c>Blend</c>, <c>BlendOp</c>, <c>ColorMask</c>, <c>Offset</c>, <c>AlphaToMask</c>, <c>Stencil</c>,
/// and <c>Tags</c>) from a candidate <c>.shader</c> file and verifies it against the extracted
/// <see cref="ShaderContractDocument"/>. Supports explicit <c>Pass</c>/<c>UsePass</c>/<c>GrabPass</c>
/// entries, <c>#pragma surface</c> shaders (including mixed explicit + surface SubShaders),
/// <c>Category</c> inheritance, and <c>[PropertyName]</c> dynamic state bindings.
/// </summary>
internal static class ShaderLabStateValidator
{
    public static List<string> Validate(string uncommentedSource, ShaderContractDocument contract)
    {
        var hasStateChecks = contract.Passes.Any(p => p.State is not null);
        var hasSubShaderTagChecks = contract.SubShaderTags is { Count: > 0 };
        if (!hasStateChecks && !hasSubShaderTagChecks)
            return [];

        var errors = new List<string>();
        var tokens = ShaderLabLexer.Tokenize(uncommentedSource);
        var subShader = ShaderLabParser.ParseFirstSubShader(tokens);
        if (subShader is null)
        {
            errors.Add("Render state validation failed: could not locate SubShader block in candidate shader");
            return errors;
        }

        if (contract.SubShaderTags is { Count: > 0 })
            ValidateSubShaderTags(contract.SubShaderTags, subShader.Tags, errors);

        if (!hasStateChecks)
            return errors;

        var surfaceIndex = subShader.Entries.FindIndex(e => e.Kind == SubShaderEntryKind.SurfaceProgram);
        if (surfaceIndex < 0)
            ValidateExplicitPasses(subShader, contract.Passes, errors);
        else
            ValidateSurfaceSubShader(subShader, surfaceIndex, contract.Passes, errors);

        return errors;
    }

    private static void ValidateSubShaderTags(
        Dictionary<string, string> expectedTags,
        Dictionary<string, string> actualTags,
        List<string> errors)
    {
        if (ShaderLabKeywords.TryGetTag(expectedTags, "QUEUE", out var expQueue) && !string.IsNullOrWhiteSpace(expQueue))
        {
            var gotQueue = ShaderLabKeywords.TryGetTag(actualTags, "QUEUE", out var gq) && !string.IsNullOrWhiteSpace(gq)
                ? gq
                : "Geometry";
            if (!string.Equals(
                    ShaderLabKeywords.NormalizeQueueTag(expQueue),
                    ShaderLabKeywords.NormalizeQueueTag(gotQueue),
                    StringComparison.OrdinalIgnoreCase))
            {
                errors.Add($"SubShader tag mismatch: Queue expected '{expQueue}', got '{gotQueue}'");
            }
        }

        if (ShaderLabKeywords.TryGetTag(expectedTags, "RENDERTYPE", out var expRenderType) && !string.IsNullOrWhiteSpace(expRenderType))
        {
            var gotRenderType = ShaderLabKeywords.TryGetTag(actualTags, "RENDERTYPE", out var grt) ? grt : "(none)";
            if (!string.Equals(expRenderType, gotRenderType, StringComparison.OrdinalIgnoreCase))
                errors.Add($"SubShader tag mismatch: RenderType expected '{expRenderType}', got '{gotRenderType}'");
        }

        if (ShaderLabKeywords.TryGetTag(expectedTags, "IGNOREPROJECTOR", out var expIgnore) && !string.IsNullOrWhiteSpace(expIgnore))
        {
            var gotIgnore = ShaderLabKeywords.TryGetTag(actualTags, "IGNOREPROJECTOR", out var gi) ? gi : "(none)";
            if (!string.Equals(expIgnore, gotIgnore, StringComparison.OrdinalIgnoreCase))
                errors.Add($"SubShader tag mismatch: IgnoreProjector expected '{expIgnore}', got '{gotIgnore}'");
        }
    }

    private static void ValidateExplicitPasses(
        ParsedSubShader subShader,
        List<ShaderContractPass> contractPasses,
        List<string> errors)
    {
        if (subShader.Entries.Count < contractPasses.Count)
        {
            errors.Add(
                $"SubShader pass count mismatch: expected {contractPasses.Count} pass entry(ies), found {subShader.Entries.Count}");
        }

        var count = Math.Min(subShader.Entries.Count, contractPasses.Count);
        for (var i = 0; i < count; i++)
            ValidateExplicitEntry(contractPasses[i], subShader.Entries[i], subShader, errors);
    }

    private static void ValidateSurfaceSubShader(
        ParsedSubShader subShader,
        int surfaceEntryIndex,
        List<ShaderContractPass> contractPasses,
        List<string> errors)
    {
        var explicitBeforeCount = surfaceEntryIndex;
        var explicitAfterCount = subShader.Entries.Count - surfaceEntryIndex - 1;
        if (explicitBeforeCount + explicitAfterCount > contractPasses.Count)
        {
            errors.Add(
                $"SubShader pass count mismatch: found {explicitBeforeCount + explicitAfterCount} explicit pass(es) around surface program, but contract only has {contractPasses.Count} pass(es)");
            return;
        }

        var surfacePragma = subShader.Entries[surfaceEntryIndex].SurfacePragma!;
        var surfacePassEndExclusive = contractPasses.Count - explicitAfterCount;

        for (var i = 0; i < contractPasses.Count; i++)
        {
            var contractPass = contractPasses[i];
            if (i < explicitBeforeCount)
            {
                ValidateExplicitEntry(contractPass, subShader.Entries[i], subShader, errors);
            }
            else if (i >= surfacePassEndExclusive)
            {
                var afterIdx = surfaceEntryIndex + 1 + (i - surfacePassEndExclusive);
                ValidateExplicitEntry(contractPass, subShader.Entries[afterIdx], subShader, errors);
            }
            else if (contractPass.Type.Equals("GrabPass", StringComparison.OrdinalIgnoreCase))
            {
                errors.Add($"Pass {contractPass.Index} kind mismatch: expected GrabPass, got SurfaceProgram");
            }
            else if (contractPass.Type.Equals("UsePass", StringComparison.OrdinalIgnoreCase))
            {
                errors.Add($"Pass {contractPass.Index} kind mismatch: expected UsePass, got SurfaceProgram");
            }
            else if (contractPass.Type.Equals("Normal", StringComparison.OrdinalIgnoreCase) &&
                     contractPass.State is not null)
            {
                var lightMode = ShaderLabKeywords.TryGetTag(contractPass.Tags, "LIGHTMODE", out var lm) ? lm : string.Empty;
                var effectiveState = SurfaceShaderStateModel.DerivePassState(subShader.State, surfacePragma, lightMode);
                ComparePassState(contractPass.Index, contractPass.State, effectiveState, errors);
            }
        }
    }

    private static void ValidateExplicitEntry(
        ShaderContractPass contractPass,
        SubShaderEntry entry,
        ParsedSubShader subShader,
        List<string> errors)
    {
        if (contractPass.Type.Equals("GrabPass", StringComparison.OrdinalIgnoreCase))
        {
            if (entry.Kind != SubShaderEntryKind.GrabPass)
                errors.Add($"Pass {contractPass.Index} kind mismatch: expected GrabPass, got {entry.Kind}");
            return;
        }

        if (contractPass.Type.Equals("UsePass", StringComparison.OrdinalIgnoreCase))
        {
            if (entry.Kind != SubShaderEntryKind.UsePass)
                errors.Add($"Pass {contractPass.Index} kind mismatch: expected UsePass, got {entry.Kind}");
            return;
        }

        if (!contractPass.Type.Equals("Normal", StringComparison.OrdinalIgnoreCase))
            return;

        if (entry.Kind != SubShaderEntryKind.ExplicitPass)
        {
            errors.Add($"Pass {contractPass.Index} kind mismatch: expected Pass, got {entry.Kind}");
            return;
        }

        if (contractPass.State is not null)
        {
            var merged = subShader.State.Clone();
            merged.ApplyOverrides(entry.State!);
            ComparePassState(contractPass.Index, contractPass.State, merged, errors);
        }

        if (ShaderLabKeywords.TryGetTag(contractPass.Tags, "LIGHTMODE", out var expLightMode) &&
            !string.IsNullOrWhiteSpace(expLightMode))
        {
            var gotLightMode = ShaderLabKeywords.TryGetTag(entry.Tags, "LIGHTMODE", out var plm) ? plm
                : ShaderLabKeywords.TryGetTag(subShader.Tags, "LIGHTMODE", out var slm) ? slm
                : string.Empty;
            if (!string.Equals(expLightMode, gotLightMode, StringComparison.OrdinalIgnoreCase))
            {
                var actualDisplay = string.IsNullOrEmpty(gotLightMode) ? "(none)" : gotLightMode;
                errors.Add($"Pass {contractPass.Index} tag mismatch: LightMode expected '{expLightMode}', got '{actualDisplay}'");
            }
        }
    }

    private static void ComparePassState(
        int passIndex,
        ShaderContractPassState expected,
        MutablePassState actual,
        List<string> errors)
    {
        if (expected.Cull is not null)
        {
            CompareScalar(
                passIndex, "Cull",
                ShaderLabKeywords.ToExpected(expected.Cull, 2),
                actual.Cull ?? ParsedStateValue.Literal(2),
                ShaderLabKeywords.FormatCull,
                errors);
        }

        if (expected.ZWrite is not null)
        {
            CompareScalar(
                passIndex, "ZWrite",
                ShaderLabKeywords.ToExpected(expected.ZWrite, 1),
                actual.ZWrite ?? ParsedStateValue.Literal(1),
                ShaderLabKeywords.FormatOnOff,
                errors);
        }

        if (expected.ZTest is not null)
        {
            CompareScalar(
                passIndex, "ZTest",
                ShaderLabKeywords.ToExpected(expected.ZTest, 4),
                actual.ZTest ?? ParsedStateValue.Literal(4),
                ShaderLabKeywords.FormatCompare,
                errors);
        }

        if (expected.Blend is { } expBlend)
        {
            CompareBlend(passIndex, expBlend, actual, errors);
            CompareBlendOp(passIndex, expBlend, actual, errors);
            if (expBlend.ColorMask is not null)
            {
                CompareScalar(
                    passIndex, "ColorMask",
                    ShaderLabKeywords.ToExpected(expBlend.ColorMask, 15),
                    actual.ColorMask ?? ParsedStateValue.Literal(15),
                    ShaderLabKeywords.FormatColorMask,
                    errors);
            }
        }

        if (expected.OffsetFactor is not null || expected.OffsetUnits is not null)
        {
            var expF = ShaderLabKeywords.ToExpected(expected.OffsetFactor, 0);
            var expU = ShaderLabKeywords.ToExpected(expected.OffsetUnits, 0);
            var actF = actual.OffsetFactor ?? ParsedStateValue.Literal(0);
            var actU = actual.OffsetUnits ?? ParsedStateValue.Literal(0);
            if (!ShaderLabKeywords.ValuesEqual(expF, actF) || !ShaderLabKeywords.ValuesEqual(expU, actU))
            {
                errors.Add(
                    $"Pass {passIndex} render state mismatch: Offset expected {ShaderLabKeywords.FormatNumber(expF)}, {ShaderLabKeywords.FormatNumber(expU)}, got {ShaderLabKeywords.FormatNumber(actF)}, {ShaderLabKeywords.FormatNumber(actU)}");
            }
        }

        if (expected.AlphaToMask is not null)
        {
            CompareScalar(
                passIndex, "AlphaToMask",
                ShaderLabKeywords.ToExpected(expected.AlphaToMask, 0),
                actual.AlphaToMask ?? ParsedStateValue.Literal(0),
                ShaderLabKeywords.FormatOnOff,
                errors);
        }

        if (expected.Stencil is { } expStencil)
            CompareStencil(passIndex, expStencil, actual, errors);
    }

    private static void CompareBlend(
        int passIndex,
        ShaderContractBlendState expected,
        MutablePassState actual,
        List<string> errors)
    {
        if (expected.SrcBlend is null && expected.DestBlend is null &&
            expected.SrcBlendAlpha is null && expected.DestBlendAlpha is null)
        {
            return;
        }

        var expSrc = ShaderLabKeywords.ToExpected(expected.SrcBlend, 1);
        var expDst = ShaderLabKeywords.ToExpected(expected.DestBlend, 0);
        var expSrcA = ShaderLabKeywords.ToExpected(expected.SrcBlendAlpha, 1);
        var expDstA = ShaderLabKeywords.ToExpected(expected.DestBlendAlpha, 0);

        var actSrc = actual.SrcBlend ?? ParsedStateValue.Literal(1);
        var actDst = actual.DestBlend ?? ParsedStateValue.Literal(0);
        var actSrcA = actual.SrcBlendAlpha ?? ParsedStateValue.Literal(1);
        var actDstA = actual.DestBlendAlpha ?? ParsedStateValue.Literal(0);

        if (!ShaderLabKeywords.ValuesEqual(expSrc, actSrc) || !ShaderLabKeywords.ValuesEqual(expDst, actDst) ||
            !ShaderLabKeywords.ValuesEqual(expSrcA, actSrcA) || !ShaderLabKeywords.ValuesEqual(expDstA, actDstA))
        {
            errors.Add(
                $"Pass {passIndex} render state mismatch: Blend expected {ShaderLabKeywords.FormatBlendTuple(expSrc, expDst, expSrcA, expDstA)}, got {ShaderLabKeywords.FormatBlendTuple(actSrc, actDst, actSrcA, actDstA)}");
        }
    }

    private static void CompareBlendOp(
        int passIndex,
        ShaderContractBlendState expected,
        MutablePassState actual,
        List<string> errors)
    {
        if (expected.BlendOp is null && expected.BlendOpAlpha is null)
            return;

        var expOp = ShaderLabKeywords.ToExpected(expected.BlendOp, 0);
        var expOpA = ShaderLabKeywords.ToExpected(expected.BlendOpAlpha, 0);
        var actOp = actual.BlendOp ?? ParsedStateValue.Literal(0);
        var actOpA = actual.BlendOpAlpha ?? ParsedStateValue.Literal(0);

        if (!ShaderLabKeywords.ValuesEqual(expOp, actOp) || !ShaderLabKeywords.ValuesEqual(expOpA, actOpA))
        {
            errors.Add(
                $"Pass {passIndex} render state mismatch: BlendOp expected {ShaderLabKeywords.FormatBlendOpTuple(expOp, expOpA)}, got {ShaderLabKeywords.FormatBlendOpTuple(actOp, actOpA)}");
        }
    }

    private static void CompareStencil(
        int passIndex,
        ShaderContractStencilState expected,
        MutablePassState actual,
        List<string> errors)
    {
        var expRef = ShaderLabKeywords.ToExpected(expected.Ref, 0);
        var expCompRaw = ShaderLabKeywords.ToExpected(expected.Comp, 8);
        var expUnset = !expCompRaw.IsProperty && Math.Abs(expCompRaw.LiteralValue) < ShaderLabKeywords.FloatEpsilon;

        // Unity serializes ReadMask=0 / WriteMask=0 / Comp=0 on unset stencil blocks.
        var expReadMask = ShaderLabKeywords.ToExpected(expected.ReadMask, 255);
        if (expUnset && !expReadMask.IsProperty && Math.Abs(expReadMask.LiteralValue) < ShaderLabKeywords.FloatEpsilon)
            expReadMask = ParsedStateValue.Literal(255);

        var expWriteMask = ShaderLabKeywords.ToExpected(expected.WriteMask, 255);
        if (expUnset && !expWriteMask.IsProperty && Math.Abs(expWriteMask.LiteralValue) < ShaderLabKeywords.FloatEpsilon)
            expWriteMask = ParsedStateValue.Literal(255);

        var expComp = expUnset ? ParsedStateValue.Literal(8) : expCompRaw;
        var expPass = ShaderLabKeywords.ToExpected(expected.Pass, 0);
        var expFail = ShaderLabKeywords.ToExpected(expected.Fail, 0);
        var expZFail = ShaderLabKeywords.ToExpected(expected.ZFail, 0);

        var actRef = actual.StencilRef ?? ParsedStateValue.Literal(0);
        var actReadMask = actual.StencilReadMask ?? ParsedStateValue.Literal(255);
        var actWriteMask = actual.StencilWriteMask ?? ParsedStateValue.Literal(255);
        var actCompRaw = actual.StencilComp ?? ParsedStateValue.Literal(8);
        var actComp = !actCompRaw.IsProperty && Math.Abs(actCompRaw.LiteralValue) < ShaderLabKeywords.FloatEpsilon
            ? ParsedStateValue.Literal(8)
            : actCompRaw;
        var actPass = actual.StencilPass ?? ParsedStateValue.Literal(0);
        var actFail = actual.StencilFail ?? ParsedStateValue.Literal(0);
        var actZFail = actual.StencilZFail ?? ParsedStateValue.Literal(0);

        CompareScalar(passIndex, "Stencil.Ref", expRef, actRef, ShaderLabKeywords.FormatNumber, errors);
        CompareScalar(passIndex, "Stencil.ReadMask", expReadMask, actReadMask, ShaderLabKeywords.FormatNumber, errors);
        CompareScalar(passIndex, "Stencil.WriteMask", expWriteMask, actWriteMask, ShaderLabKeywords.FormatNumber, errors);
        CompareScalar(passIndex, "Stencil.Comp", expComp, actComp, ShaderLabKeywords.FormatCompare, errors);
        CompareScalar(passIndex, "Stencil.Pass", expPass, actPass, ShaderLabKeywords.FormatStencilOp, errors);
        CompareScalar(passIndex, "Stencil.Fail", expFail, actFail, ShaderLabKeywords.FormatStencilOp, errors);
        CompareScalar(passIndex, "Stencil.ZFail", expZFail, actZFail, ShaderLabKeywords.FormatStencilOp, errors);
    }

    private static void CompareScalar(
        int passIndex,
        string fieldName,
        ParsedStateValue expected,
        ParsedStateValue actual,
        Func<ParsedStateValue, string> formatter,
        List<string> errors)
    {
        if (!ShaderLabKeywords.ValuesEqual(expected, actual))
        {
            errors.Add(
                $"Pass {passIndex} render state mismatch: {fieldName} expected {formatter(expected)}, got {formatter(actual)}");
        }
    }
}
