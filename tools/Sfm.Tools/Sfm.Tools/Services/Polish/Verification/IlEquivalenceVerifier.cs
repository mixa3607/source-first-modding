using AsmResolver.DotNet;
using AsmResolver.DotNet.Code.Cil;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

namespace Sfm.Tools.Services.Polish.Verification;

public interface IIlEquivalenceVerifier
{
    IlVerificationResult Verify(
        CSharpCompilation beforeCompilation,
        SyntaxTree originalTree,
        string modifiedSource,
        CSharpParseOptions parseOptions,
        IReadOnlyList<AuthorizedParameterRename> authorizedParamRenames,
        IReadOnlyList<AuthorizedLiftedLocalRename> authorizedLiftedRenames,
        IReadOnlySet<string> targetTypeFullNames,
        IReadOnlyList<AuthorizedPrivateMemberRename>? authorizedPrivateMemberRenames = null);

    IlVerificationResult Verify(
        CSharpCompilation beforeCompilation,
        IReadOnlyList<(SyntaxTree OriginalTree, string ModifiedSource)> edits,
        CSharpParseOptions parseOptions,
        IReadOnlyList<AuthorizedParameterRename> authorizedParamRenames,
        IReadOnlyList<AuthorizedLiftedLocalRename> authorizedLiftedRenames,
        IReadOnlySet<string> targetTypeFullNames,
        IReadOnlyList<AuthorizedPrivateMemberRename>? authorizedPrivateMemberRenames = null);

    List<string> VerifyBaselineCompiles(CSharpCompilation beforeCompilation);

    IlVerificationResult VerifyCompilations(
        CSharpCompilation beforeCompilation,
        CSharpCompilation afterCompilation,
        IReadOnlyList<AuthorizedParameterRename> authorizedParamRenames,
        IReadOnlyList<AuthorizedLiftedLocalRename> authorizedLiftedRenames,
        IReadOnlySet<string> targetTypeFullNames,
        IReadOnlyList<AuthorizedPrivateMemberRename>? authorizedPrivateMemberRenames = null);
}

internal sealed class IlEquivalenceVerifier : IIlEquivalenceVerifier
{
    private const int MaxDiffs = 50;

    public IlVerificationResult Verify(
        CSharpCompilation beforeCompilation,
        SyntaxTree originalTree,
        string modifiedSource,
        CSharpParseOptions parseOptions,
        IReadOnlyList<AuthorizedParameterRename> authorizedParamRenames,
        IReadOnlyList<AuthorizedLiftedLocalRename> authorizedLiftedRenames,
        IReadOnlySet<string> targetTypeFullNames,
        IReadOnlyList<AuthorizedPrivateMemberRename>? authorizedPrivateMemberRenames = null) =>
        Verify(
            beforeCompilation,
            [(originalTree, modifiedSource)],
            parseOptions,
            authorizedParamRenames,
            authorizedLiftedRenames,
            targetTypeFullNames,
            authorizedPrivateMemberRenames);

    public IlVerificationResult Verify(
        CSharpCompilation beforeCompilation,
        IReadOnlyList<(SyntaxTree OriginalTree, string ModifiedSource)> edits,
        CSharpParseOptions parseOptions,
        IReadOnlyList<AuthorizedParameterRename> authorizedParamRenames,
        IReadOnlyList<AuthorizedLiftedLocalRename> authorizedLiftedRenames,
        IReadOnlySet<string> targetTypeFullNames,
        IReadOnlyList<AuthorizedPrivateMemberRename>? authorizedPrivateMemberRenames = null)
    {
        var afterCompilation = beforeCompilation;
        foreach (var (originalTree, modifiedSource) in edits)
        {
            var modifiedTree = CSharpSyntaxTree.ParseText(
                modifiedSource,
                parseOptions,
                path: originalTree.FilePath,
                encoding: originalTree.Encoding);
            afterCompilation = afterCompilation.ReplaceSyntaxTree(originalTree, modifiedTree);
        }

        return VerifyCompilations(
            beforeCompilation,
            afterCompilation,
            authorizedParamRenames,
            authorizedLiftedRenames,
            targetTypeFullNames,
            authorizedPrivateMemberRenames);
    }

    public List<string> VerifyBaselineCompiles(CSharpCompilation beforeCompilation)
    {
        var compileErrors = new List<string>();
        TryEmitAssembly(beforeCompilation, "before", compileErrors);
        return compileErrors;
    }

    public IlVerificationResult VerifyCompilations(
        CSharpCompilation beforeCompilation,
        CSharpCompilation afterCompilation,
        IReadOnlyList<AuthorizedParameterRename> authorizedParamRenames,
        IReadOnlyList<AuthorizedLiftedLocalRename> authorizedLiftedRenames,
        IReadOnlySet<string> targetTypeFullNames,
        IReadOnlyList<AuthorizedPrivateMemberRename>? authorizedPrivateMemberRenames = null)
    {
        var compileErrors = new List<string>();

        var beforeBytes = TryEmitAssembly(beforeCompilation, "before", compileErrors);
        if (beforeBytes is null)
            return new IlVerificationResult(false, compileErrors, [], 0, 0, 0);

        var afterBytes = TryEmitAssembly(afterCompilation, "after", compileErrors);
        if (afterBytes is null)
            return new IlVerificationResult(false, compileErrors, [], 0, 0, 0);

        var beforeModule = ModuleDefinition.FromBytes(beforeBytes);
        var afterModule = ModuleDefinition.FromBytes(afterBytes);

        return CompareModules(
            beforeModule,
            afterModule,
            authorizedParamRenames,
            authorizedLiftedRenames,
            targetTypeFullNames,
            authorizedPrivateMemberRenames ?? []);
    }

    private static byte[]? TryEmitAssembly(CSharpCompilation compilation, string label, List<string> compileErrors)
    {
        using var ms = new MemoryStream();
        var emit = compilation.Emit(ms);
        if (emit.Success)
            return ms.ToArray();

        foreach (var d in emit.Diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error))
            compileErrors.Add($"[{label}] {FormatDiagnostic(d)}");
        return null;
    }

    private static IlVerificationResult CompareModules(
        ModuleDefinition beforeModule,
        ModuleDefinition afterModule,
        IReadOnlyList<AuthorizedParameterRename> authorizedParamRenames,
        IReadOnlyList<AuthorizedLiftedLocalRename> authorizedLiftedRenames,
        IReadOnlySet<string> targetTypeFullNames,
        IReadOnlyList<AuthorizedPrivateMemberRename> authorizedPrivateMemberRenames)
    {
        var diffs = new List<IlDiffEntry>();
        var checkedTypes = 0;
        var checkedMethods = 0;
        var checkedInstructions = 0;

        var beforeTypes = beforeModule.GetAllTypes().ToDictionary(t => t.FullName, StringComparer.Ordinal);
        var afterTypes = afterModule.GetAllTypes().ToDictionary(t => t.FullName, StringComparer.Ordinal);

        var mapping = new IlRenameMapping(
            beforeTypes,
            afterTypes,
            authorizedParamRenames,
            authorizedLiftedRenames,
            targetTypeFullNames,
            authorizedPrivateMemberRenames);

        if (beforeTypes.Count != afterTypes.Count)
        {
            var matchedAfterNames = mapping.GetMatchedAfterTypeNames();
            var onlyBefore = beforeTypes.Keys.Where(k => !mapping.ContainsBeforeType(k)).Take(5);
            var onlyAfter = afterTypes.Keys.Where(k => !matchedAfterNames.Contains(k)).Take(5);
            diffs.Add(new IlDiffEntry(
                "<Module>",
                null,
                "TypeSet",
                null,
                $"count={beforeTypes.Count}, extra=[{string.Join(", ", onlyBefore)}]",
                $"count={afterTypes.Count}, extra=[{string.Join(", ", onlyAfter)}]"));
        }

        var orderedTypeNames = beforeTypes.Keys
            .OrderByDescending(mapping.IsTargetOrNestedInTarget)
            .ThenBy(name => name, StringComparer.Ordinal)
            .ToList();

        foreach (var typeName in orderedTypeNames)
        {
            if (diffs.Count >= MaxDiffs)
                break;

            var bt = beforeTypes[typeName];
            if (!mapping.TryGetAfterType(typeName, out var at))
            {
                diffs.Add(new IlDiffEntry(typeName, null, "MissingType", null, typeName, "<missing>"));
                continue;
            }

            checkedTypes++;
            CompareTypeMetadataAndFields(bt, at, mapping, diffs);

            if (mapping.HasAuthorizedPrivateMemberRenames)
                mapping.RegisterAuthorizedMethodRenames(bt, at);
        }

        foreach (var typeName in orderedTypeNames)
        {
            if (diffs.Count >= MaxDiffs)
                break;

            var bt = beforeTypes[typeName];
            if (!mapping.TryGetAfterType(typeName, out var at))
                continue;

            CompareTypeMethods(bt, at, mapping, diffs, ref checkedMethods, ref checkedInstructions);
        }

        return new IlVerificationResult(
            Passed: diffs.Count == 0,
            CompileErrors: [],
            Diffs: diffs,
            CheckedTypes: checkedTypes,
            CheckedMethods: checkedMethods,
            CheckedInstructions: checkedInstructions);
    }

    private static void CompareTypeMetadataAndFields(
        TypeDefinition bt,
        TypeDefinition at,
        IlRenameMapping mapping,
        List<IlDiffEntry> diffs)
    {
        if (bt.Attributes != at.Attributes)
            diffs.Add(new IlDiffEntry(bt.FullName, null, "TypeAttributes", null, bt.Attributes.ToString(), at.Attributes.ToString()));

        var bBase = bt.BaseType?.FullName ?? "";
        var aBase = mapping.NormalizeTypeText(at.BaseType?.FullName ?? "");
        if (!string.Equals(bBase, aBase, StringComparison.Ordinal))
            diffs.Add(new IlDiffEntry(bt.FullName, null, "BaseType", null, bBase, aBase));

        var bIfaces = string.Join(", ", bt.Interfaces.Select(i => i.Interface?.FullName ?? "").OrderBy(x => x, StringComparer.Ordinal));
        var aIfaces = string.Join(", ", at.Interfaces.Select(i => mapping.NormalizeTypeText(i.Interface?.FullName ?? "")).OrderBy(x => x, StringComparer.Ordinal));
        if (!string.Equals(bIfaces, aIfaces, StringComparison.Ordinal))
            diffs.Add(new IlDiffEntry(bt.FullName, null, "Interfaces", null, bIfaces, aIfaces));

        var bAttrs = CilMetadataFormatter.FormatCustomAttributes(bt.CustomAttributes);
        var aAttrs = mapping.NormalizeTypeText(CilMetadataFormatter.FormatCustomAttributes(at.CustomAttributes));
        if (!string.Equals(bAttrs, aAttrs, StringComparison.Ordinal))
            diffs.Add(new IlDiffEntry(bt.FullName, null, "TypeCustomAttributes", null, bAttrs, aAttrs));

        if (bt.Fields.Count != at.Fields.Count)
        {
            diffs.Add(new IlDiffEntry(bt.FullName, null, "FieldCount", null, bt.Fields.Count.ToString(), at.Fields.Count.ToString()));
        }
        else
        {
            for (var i = 0; i < bt.Fields.Count; i++)
            {
                var bf = bt.Fields[i];
                var af = at.Fields[i];
                var bName = bf.Name?.Value ?? "";
                var aName = af.Name?.Value ?? "";

                if (!string.Equals(bName, aName, StringComparison.Ordinal) &&
                    !mapping.TryAuthorizeFieldRename(bt, at, bf, af, bName, aName))
                {
                    diffs.Add(new IlDiffEntry(bt.FullName, bName, "FieldName", null, bName, aName));
                }

                if (bf.Attributes != af.Attributes)
                    diffs.Add(new IlDiffEntry(bt.FullName, bName, "FieldAttributes", null, bf.Attributes.ToString(), af.Attributes.ToString()));

                var bSig = bf.Signature?.ToString() ?? "";
                var aSig = mapping.NormalizeTypeText(af.Signature?.ToString() ?? "");
                if (!string.Equals(bSig, aSig, StringComparison.Ordinal))
                    diffs.Add(new IlDiffEntry(bt.FullName, bName, "FieldSignature", null, bSig, aSig));

                var bFAttrs = CilMetadataFormatter.FormatCustomAttributes(bf.CustomAttributes);
                var aFAttrs = mapping.NormalizeTypeText(CilMetadataFormatter.FormatCustomAttributes(af.CustomAttributes));
                if (!string.Equals(bFAttrs, aFAttrs, StringComparison.Ordinal))
                    diffs.Add(new IlDiffEntry(bt.FullName, bName, "FieldCustomAttributes", null, bFAttrs, aFAttrs));
            }
        }

        var bProps = bt.Properties.Select(CilMetadataFormatter.FormatProperty).ToList();
        var aProps = at.Properties.Select(p => mapping.NormalizeTypeText(CilMetadataFormatter.FormatProperty(p))).ToList();
        if (!bProps.SequenceEqual(aProps, StringComparer.Ordinal))
        {
            diffs.Add(new IlDiffEntry(
                bt.FullName, null, "Properties", null,
                string.Join("; ", bProps), string.Join("; ", aProps)));
        }

        var bEvents = bt.Events.Select(CilMetadataFormatter.FormatEvent).ToList();
        var aEvents = at.Events.Select(e => mapping.NormalizeTypeText(CilMetadataFormatter.FormatEvent(e))).ToList();
        if (!bEvents.SequenceEqual(aEvents, StringComparer.Ordinal))
        {
            diffs.Add(new IlDiffEntry(
                bt.FullName, null, "Events", null,
                string.Join("; ", bEvents), string.Join("; ", aEvents)));
        }
    }

    private static void CompareTypeMethods(
        TypeDefinition bt,
        TypeDefinition at,
        IlRenameMapping mapping,
        List<IlDiffEntry> diffs,
        ref int checkedMethods,
        ref int checkedInstructions)
    {
        if (bt.Methods.Count != at.Methods.Count)
        {
            diffs.Add(new IlDiffEntry(
                bt.FullName, null, "MethodCount", null,
                bt.Methods.Count.ToString(), at.Methods.Count.ToString()));
            return;
        }

        for (var m = 0; m < bt.Methods.Count; m++)
        {
            if (diffs.Count >= MaxDiffs)
                return;

            var bm = bt.Methods[m];
            var am = at.Methods[m];
            var methodLabel = CilMetadataFormatter.FormatMethodKey(bm);

            checkedMethods++;

            var bKey = CilMetadataFormatter.FormatMethodKey(bm);
            var aKey = mapping.FormatNormalizedMethodKey(bt.FullName, am);
            if (!string.Equals(bKey, aKey, StringComparison.Ordinal))
            {
                diffs.Add(new IlDiffEntry(bt.FullName, methodLabel, "MethodSignature", null, bKey, aKey));
                continue;
            }

            if (bm.Attributes != am.Attributes)
                diffs.Add(new IlDiffEntry(bt.FullName, methodLabel, "MethodAttributes", null, bm.Attributes.ToString(), am.Attributes.ToString()));

            if (bm.ImplAttributes != am.ImplAttributes)
                diffs.Add(new IlDiffEntry(bt.FullName, methodLabel, "MethodImplAttributes", null, bm.ImplAttributes.ToString(), am.ImplAttributes.ToString()));

            var bMAttrs = CilMetadataFormatter.FormatCustomAttributes(bm.CustomAttributes);
            var aMAttrs = mapping.NormalizeTypeText(CilMetadataFormatter.FormatCustomAttributes(am.CustomAttributes));
            if (!string.Equals(bMAttrs, aMAttrs, StringComparison.Ordinal))
                diffs.Add(new IlDiffEntry(bt.FullName, methodLabel, "MethodCustomAttributes", null, bMAttrs, aMAttrs));

            CompareMethodParameters(bt, bm, am, mapping, diffs);
            CompareMethodBody(
                bt.FullName,
                methodLabel,
                bm.CilMethodBody,
                am.CilMethodBody,
                mapping,
                diffs,
                ref checkedInstructions);
        }
    }

    private static void CompareMethodParameters(
        TypeDefinition bt,
        MethodDefinition bm,
        MethodDefinition am,
        IlRenameMapping mapping,
        List<IlDiffEntry> diffs)
    {
        var methodLabel = CilMetadataFormatter.FormatMethodKey(bm);
        if (bm.ParameterDefinitions.Count != am.ParameterDefinitions.Count)
        {
            diffs.Add(new IlDiffEntry(
                bt.FullName, methodLabel, "ParameterCount", null,
                bm.ParameterDefinitions.Count.ToString(), am.ParameterDefinitions.Count.ToString()));
            return;
        }

        for (var i = 0; i < bm.ParameterDefinitions.Count; i++)
        {
            var bp = bm.ParameterDefinitions[i];
            var ap = am.ParameterDefinitions[i];

            if (bp.Sequence != ap.Sequence || bp.Attributes != ap.Attributes)
            {
                diffs.Add(new IlDiffEntry(
                    bt.FullName, methodLabel, "ParameterMetadata", null,
                    $"seq={bp.Sequence} attr={bp.Attributes}",
                    $"seq={ap.Sequence} attr={ap.Attributes}"));
                continue;
            }

            var bName = bp.Name?.Value ?? "";
            var aName = ap.Name?.Value ?? "";
            if (!string.Equals(bName, aName, StringComparison.Ordinal) &&
                !mapping.IsAuthorizedParameterRename(bt, bm, bp.Sequence - 1, bName, aName))
            {
                diffs.Add(new IlDiffEntry(bt.FullName, methodLabel, "ParameterName", null, bName, aName));
            }

            var bPAttrs = CilMetadataFormatter.FormatCustomAttributes(bp.CustomAttributes);
            var aPAttrs = mapping.NormalizeTypeText(CilMetadataFormatter.FormatCustomAttributes(ap.CustomAttributes));
            if (!string.Equals(bPAttrs, aPAttrs, StringComparison.Ordinal))
                diffs.Add(new IlDiffEntry(bt.FullName, methodLabel, "ParameterCustomAttributes", null, bPAttrs, aPAttrs));
        }
    }

    private static void CompareMethodBody(
        string typeName,
        string methodLabel,
        CilMethodBody? beforeBody,
        CilMethodBody? afterBody,
        IlRenameMapping mapping,
        List<IlDiffEntry> diffs,
        ref int checkedInstructions)
    {
        if (beforeBody is null && afterBody is null)
            return;

        if (beforeBody is null || afterBody is null)
        {
            diffs.Add(new IlDiffEntry(
                typeName, methodLabel, "MethodBodyPresence", null,
                beforeBody is null ? "<null>" : "<body>",
                afterBody is null ? "<null>" : "<body>"));
            return;
        }

        if (beforeBody.InitializeLocals != afterBody.InitializeLocals)
        {
            diffs.Add(new IlDiffEntry(
                typeName, methodLabel, "InitializeLocals", null,
                beforeBody.InitializeLocals.ToString(), afterBody.InitializeLocals.ToString()));
        }

        if (beforeBody.MaxStack != afterBody.MaxStack)
        {
            diffs.Add(new IlDiffEntry(
                typeName, methodLabel, "MaxStack", null,
                beforeBody.MaxStack.ToString(), afterBody.MaxStack.ToString()));
        }

        if (beforeBody.LocalVariables.Count != afterBody.LocalVariables.Count)
        {
            diffs.Add(new IlDiffEntry(
                typeName, methodLabel, "LocalVariablesCount", null,
                beforeBody.LocalVariables.Count.ToString(), afterBody.LocalVariables.Count.ToString()));
        }
        else
        {
            for (var i = 0; i < beforeBody.LocalVariables.Count; i++)
            {
                var bType = beforeBody.LocalVariables[i].VariableType.ToString();
                var aType = mapping.NormalizeTypeText(afterBody.LocalVariables[i].VariableType.ToString());
                if (!string.Equals(bType, aType, StringComparison.Ordinal))
                    diffs.Add(new IlDiffEntry(typeName, methodLabel, $"LocalVariable[{i}]", null, bType, aType));
            }
        }

        var beforeOffsets = CilMetadataFormatter.BuildOffsetToIndexMap(beforeBody.Instructions);
        var afterOffsets = CilMetadataFormatter.BuildOffsetToIndexMap(afterBody.Instructions);

        if (beforeBody.ExceptionHandlers.Count != afterBody.ExceptionHandlers.Count)
        {
            diffs.Add(new IlDiffEntry(
                typeName, methodLabel, "ExceptionHandlersCount", null,
                beforeBody.ExceptionHandlers.Count.ToString(), afterBody.ExceptionHandlers.Count.ToString()));
        }
        else
        {
            for (var i = 0; i < beforeBody.ExceptionHandlers.Count; i++)
            {
                var bh = CilMetadataFormatter.FormatExceptionHandler(beforeBody.ExceptionHandlers[i], beforeOffsets);
                var ah = mapping.NormalizeTypeText(CilMetadataFormatter.FormatExceptionHandler(afterBody.ExceptionHandlers[i], afterOffsets));
                if (!string.Equals(bh, ah, StringComparison.Ordinal))
                    diffs.Add(new IlDiffEntry(typeName, methodLabel, $"ExceptionHandler[{i}]", null, bh, ah));
            }
        }

        var bCount = beforeBody.Instructions.Count;
        var aCount = afterBody.Instructions.Count;
        var minCount = Math.Min(bCount, aCount);

        for (var i = 0; i < minCount; i++)
        {
            checkedInstructions++;
            var bi = beforeBody.Instructions[i];
            var ai = afterBody.Instructions[i];

            var bOp = CilMetadataFormatter.FormatInstruction(bi, beforeOffsets, mapping: null);
            var aOp = CilMetadataFormatter.FormatInstruction(ai, afterOffsets, mapping);
            if (!string.Equals(bOp, aOp, StringComparison.Ordinal))
            {
                diffs.Add(new IlDiffEntry(typeName, methodLabel, "Instruction", i, bOp, aOp));
                if (diffs.Count >= MaxDiffs)
                    return;
            }
        }

        if (bCount != aCount)
        {
            diffs.Add(new IlDiffEntry(
                typeName, methodLabel, "InstructionCount", minCount,
                $"count={bCount}", $"count={aCount}"));
        }
    }

    private static string FormatDiagnostic(Diagnostic d)
    {
        var span = d.Location.GetLineSpan();
        var file = Path.GetFileName(span.Path ?? "");
        var line = span.IsValid ? span.StartLinePosition.Line + 1 : 0;
        var col = span.IsValid ? span.StartLinePosition.Character + 1 : 0;
        return $"{file}({line},{col}): {d.Id}: {d.GetMessage()}";
    }
}
