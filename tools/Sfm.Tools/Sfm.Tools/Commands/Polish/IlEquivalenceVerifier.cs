using AsmResolver.DotNet;
using AsmResolver.DotNet.Code.Cil;
using AsmResolver.DotNet.Collections;
using AsmResolver.DotNet.Signatures;
using AsmResolver.PE.DotNet.Cil;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

namespace Sfm.Tools.Commands.Polish;

internal sealed record IlVerificationResult(
    bool Passed,
    List<string> CompileErrors,
    List<IlDiffEntry> Diffs,
    int CheckedTypes,
    int CheckedMethods,
    int CheckedInstructions);

internal static class IlEquivalenceVerifier
{
    private const int MaxDiffs = 50;

    public static IlVerificationResult Verify(
        CSharpCompilation beforeCompilation,
        SyntaxTree originalTree,
        string modifiedSource,
        CSharpParseOptions parseOptions,
        IReadOnlyList<AuthorizedParameterRename> authorizedParamRenames,
        IReadOnlyList<AuthorizedLiftedLocalRename> authorizedLiftedRenames,
        IReadOnlySet<string> targetTypeFullNames,
        IReadOnlyList<AuthorizedPrivateMemberRename>? authorizedPrivateMemberRenames = null)
    {
        var modifiedTree = CSharpSyntaxTree.ParseText(
            modifiedSource,
            parseOptions,
            path: originalTree.FilePath,
            encoding: originalTree.Encoding);

        var afterCompilation = beforeCompilation.ReplaceSyntaxTree(originalTree, modifiedTree);

        return VerifyCompilations(
            beforeCompilation,
            afterCompilation,
            authorizedParamRenames,
            authorizedLiftedRenames,
            targetTypeFullNames,
            authorizedPrivateMemberRenames);
    }

    public static List<string> VerifyBaselineCompiles(CSharpCompilation beforeCompilation)
    {
        var compileErrors = new List<string>();
        using var beforeMs = new MemoryStream();
        var beforeEmit = beforeCompilation.Emit(beforeMs);
        if (!beforeEmit.Success)
        {
            foreach (var d in beforeEmit.Diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error))
                compileErrors.Add($"[before] {FormatDiagnostic(d)}");
        }

        return compileErrors;
    }

    public static IlVerificationResult VerifyCompilations(
        CSharpCompilation beforeCompilation,
        CSharpCompilation afterCompilation,
        IReadOnlyList<AuthorizedParameterRename> authorizedParamRenames,
        IReadOnlyList<AuthorizedLiftedLocalRename> authorizedLiftedRenames,
        IReadOnlySet<string> targetTypeFullNames,
        IReadOnlyList<AuthorizedPrivateMemberRename>? authorizedPrivateMemberRenames = null)
    {
        var compileErrors = new List<string>();

        using var beforeMs = new MemoryStream();
        var beforeEmit = beforeCompilation.Emit(beforeMs);
        if (!beforeEmit.Success)
        {
            foreach (var d in beforeEmit.Diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error))
                compileErrors.Add($"[before] {FormatDiagnostic(d)}");
            return new IlVerificationResult(false, compileErrors, [], 0, 0, 0);
        }

        using var afterMs = new MemoryStream();
        var afterEmit = afterCompilation.Emit(afterMs);
        if (!afterEmit.Success)
        {
            foreach (var d in afterEmit.Diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error))
                compileErrors.Add($"[after] {FormatDiagnostic(d)}");
            return new IlVerificationResult(false, compileErrors, [], 0, 0, 0);
        }

        var beforeModule = ModuleDefinition.FromBytes(beforeMs.ToArray());
        var afterModule = ModuleDefinition.FromBytes(afterMs.ToArray());

        return CompareModules(
            beforeModule,
            afterModule,
            authorizedParamRenames,
            authorizedLiftedRenames,
            targetTypeFullNames,
            authorizedPrivateMemberRenames ?? []);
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

        var (beforeToAfterType, typeBackMap) = MatchModuleTypes(
            beforeTypes,
            afterTypes,
            authorizedPrivateMemberRenames,
            targetTypeFullNames);
        var typeBackMapOrdered = typeBackMap
            .OrderByDescending(kv => kv.Key.Length)
            .ThenBy(kv => kv.Key, StringComparer.Ordinal)
            .ToList();

        if (beforeTypes.Count != afterTypes.Count)
        {
            var matchedAfterNames = new HashSet<string>(beforeToAfterType.Values.Select(t => t.FullName), StringComparer.Ordinal);
            var onlyBefore = beforeTypes.Keys.Where(k => !beforeToAfterType.ContainsKey(k)).Take(5);
            var onlyAfter = afterTypes.Keys.Where(k => !matchedAfterNames.Contains(k)).Take(5);
            diffs.Add(new IlDiffEntry(
                "<Module>",
                null,
                "TypeSet",
                null,
                $"count={beforeTypes.Count}, extra=[{string.Join(", ", onlyBefore)}]",
                $"count={afterTypes.Count}, extra=[{string.Join(", ", onlyAfter)}]"));
        }

        var fieldBackMap = new Dictionary<string, string>(StringComparer.Ordinal);
        var methodBackMap = new Dictionary<string, string>(StringComparer.Ordinal);

        var orderedTypeNames = beforeTypes.Keys
            .OrderByDescending(name => IsTargetOrNestedInTarget(name, targetTypeFullNames))
            .ThenBy(name => name, StringComparer.Ordinal)
            .ToList();

        foreach (var typeName in orderedTypeNames)
        {
            if (diffs.Count >= MaxDiffs)
                break;

            var bt = beforeTypes[typeName];
            if (!beforeToAfterType.TryGetValue(typeName, out var at))
            {
                diffs.Add(new IlDiffEntry(typeName, null, "MissingType", null, typeName, "<missing>"));
                continue;
            }

            checkedTypes++;
            CompareTypeMetadataAndFields(
                bt,
                at,
                authorizedLiftedRenames,
                authorizedPrivateMemberRenames,
                targetTypeFullNames,
                typeBackMapOrdered,
                fieldBackMap,
                diffs);

            if (authorizedPrivateMemberRenames.Count > 0)
            {
                RegisterAuthorizedMethodRenames(
                    bt,
                    at,
                    authorizedPrivateMemberRenames,
                    targetTypeFullNames,
                    typeBackMapOrdered,
                    methodBackMap);
            }
        }

        foreach (var typeName in orderedTypeNames)
        {
            if (diffs.Count >= MaxDiffs)
                break;

            var bt = beforeTypes[typeName];
            if (!beforeToAfterType.TryGetValue(typeName, out var at))
                continue;

            CompareTypeMethods(
                bt,
                at,
                authorizedParamRenames,
                targetTypeFullNames,
                typeBackMapOrdered,
                fieldBackMap,
                methodBackMap,
                diffs,
                ref checkedMethods,
                ref checkedInstructions);
        }

        return new IlVerificationResult(
            Passed: diffs.Count == 0,
            CompileErrors: [],
            Diffs: diffs,
            CheckedTypes: checkedTypes,
            CheckedMethods: checkedMethods,
            CheckedInstructions: checkedInstructions);
    }

    private static (Dictionary<string, TypeDefinition> BeforeToAfter, Dictionary<string, string> TypeBackMap)
        MatchModuleTypes(
            Dictionary<string, TypeDefinition> beforeTypes,
            Dictionary<string, TypeDefinition> afterTypes,
            IReadOnlyList<AuthorizedPrivateMemberRename> authorizedPrivateMemberRenames,
            IReadOnlySet<string> targetTypeFullNames)
    {
        var beforeToAfter = new Dictionary<string, TypeDefinition>(StringComparer.Ordinal);
        var typeBackMap = new Dictionary<string, string>(StringComparer.Ordinal);
        var methodRenames = authorizedPrivateMemberRenames
            .Where(r => string.Equals(r.Kind, "method", StringComparison.Ordinal))
            .ToList();

        foreach (var (beforeName, bt) in beforeTypes)
        {
            if (afterTypes.TryGetValue(beforeName, out var exactAt))
            {
                beforeToAfter[beforeName] = exactAt;
                continue;
            }

            if (methodRenames.Count == 0 ||
                !IsCompilerGenerated(bt) ||
                !IsTargetOrNestedInTarget(beforeName, targetTypeFullNames))
            {
                continue;
            }

            foreach (var r in methodRenames)
            {
                var prefix = $"{r.ContainingTypeFullName}+";
                if (!beforeName.StartsWith(prefix, StringComparison.Ordinal))
                    continue;

                var suffix = beforeName[prefix.Length..];
                var oldToken = $"<{r.OldName}>";
                var idx = suffix.IndexOf(oldToken, StringComparison.Ordinal);
                if (idx < 0)
                    continue;

                var afterSuffix = $"{suffix[..idx]}<{r.NewName}>{suffix[(idx + oldToken.Length)..]}";
                var candidateAfterName = $"{prefix}{afterSuffix}";
                if (afterTypes.TryGetValue(candidateAfterName, out var mappedAt) && IsCompilerGenerated(mappedAt))
                {
                    beforeToAfter[beforeName] = mappedAt;
                    typeBackMap[candidateAfterName] = beforeName;
                    break;
                }
            }
        }

        return (beforeToAfter, typeBackMap);
    }

    private static void RegisterAuthorizedMethodRenames(
        TypeDefinition bt,
        TypeDefinition at,
        IReadOnlyList<AuthorizedPrivateMemberRename> authorizedPrivateMemberRenames,
        IReadOnlySet<string> targetTypeFullNames,
        IReadOnlyList<KeyValuePair<string, string>> typeBackMapOrdered,
        Dictionary<string, string> methodBackMap)
    {
        if (bt.Methods.Count != at.Methods.Count)
            return;

        if (!IsTargetOrNestedInTarget(bt.FullName, targetTypeFullNames))
            return;

        var isCompilerGenType = IsCompilerGenerated(bt) && IsCompilerGenerated(at);
        for (var m = 0; m < bt.Methods.Count; m++)
        {
            var bm = bt.Methods[m];
            var am = at.Methods[m];
            var bName = bm.Name?.Value ?? "";
            var aName = am.Name?.Value ?? "";
            if (string.Equals(bName, aName, StringComparison.Ordinal))
                continue;

            if (bm.GenericParameters.Count != am.GenericParameters.Count)
                continue;

            var bSig = bm.Signature?.ToString() ?? "";
            var aSig = NormalizeTypeText(am.Signature?.ToString() ?? "", typeBackMapOrdered);
            if (!string.Equals(bSig, aSig, StringComparison.Ordinal))
                continue;

            var allowed = bm.IsPrivate && am.IsPrivate &&
                          IsAuthorizedPrivateMethodRename(bt.FullName, bm, aName, authorizedPrivateMemberRenames);

            if (!allowed && (isCompilerGenType || (IsCompilerGenerated(bm) && IsCompilerGenerated(am))))
            {
                allowed = IsAuthorizedCompilerGeneratedMethodRename(
                    bt.FullName, bName, aName, authorizedPrivateMemberRenames);
            }

            if (allowed)
                methodBackMap[FormatMethodMapKey(bt.FullName, aName, am.GenericParameters.Count, aSig)] = bName;
        }
    }

    private static void CompareTypeMetadataAndFields(
        TypeDefinition bt,
        TypeDefinition at,
        IReadOnlyList<AuthorizedLiftedLocalRename> authorizedLiftedRenames,
        IReadOnlyList<AuthorizedPrivateMemberRename> authorizedPrivateMemberRenames,
        IReadOnlySet<string> targetTypeFullNames,
        IReadOnlyList<KeyValuePair<string, string>> typeBackMapOrdered,
        Dictionary<string, string> fieldBackMap,
        List<IlDiffEntry> diffs)
    {
        if (bt.Attributes != at.Attributes)
            diffs.Add(new IlDiffEntry(bt.FullName, null, "TypeAttributes", null, bt.Attributes.ToString(), at.Attributes.ToString()));

        var bBase = bt.BaseType?.FullName ?? "";
        var aBase = NormalizeTypeText(at.BaseType?.FullName ?? "", typeBackMapOrdered);
        if (!string.Equals(bBase, aBase, StringComparison.Ordinal))
            diffs.Add(new IlDiffEntry(bt.FullName, null, "BaseType", null, bBase, aBase));

        var bIfaces = string.Join(", ", bt.Interfaces.Select(i => i.Interface?.FullName ?? "").OrderBy(x => x, StringComparer.Ordinal));
        var aIfaces = string.Join(", ", at.Interfaces.Select(i => NormalizeTypeText(i.Interface?.FullName ?? "", typeBackMapOrdered)).OrderBy(x => x, StringComparer.Ordinal));
        if (!string.Equals(bIfaces, aIfaces, StringComparison.Ordinal))
            diffs.Add(new IlDiffEntry(bt.FullName, null, "Interfaces", null, bIfaces, aIfaces));

        var bAttrs = FormatCustomAttributes(bt.CustomAttributes);
        var aAttrs = NormalizeTypeText(FormatCustomAttributes(at.CustomAttributes), typeBackMapOrdered);
        if (!string.Equals(bAttrs, aAttrs, StringComparison.Ordinal))
            diffs.Add(new IlDiffEntry(bt.FullName, null, "TypeCustomAttributes", null, bAttrs, aAttrs));

        if (bt.Fields.Count != at.Fields.Count)
        {
            diffs.Add(new IlDiffEntry(bt.FullName, null, "FieldCount", null, bt.Fields.Count.ToString(), at.Fields.Count.ToString()));
        }
        else
        {
            var inTarget = IsTargetOrNestedInTarget(bt.FullName, targetTypeFullNames);
            var isCompilerGenInTarget = IsCompilerGenerated(bt) && IsCompilerGenerated(at) && inTarget;

            for (var i = 0; i < bt.Fields.Count; i++)
            {
                var bf = bt.Fields[i];
                var af = at.Fields[i];
                var bName = bf.Name?.Value ?? "";
                var aName = af.Name?.Value ?? "";

                if (!string.Equals(bName, aName, StringComparison.Ordinal))
                {
                    if (isCompilerGenInTarget &&
                        IsAuthorizedLiftedFieldRename(bt.FullName, bName, aName, authorizedLiftedRenames))
                    {
                        fieldBackMap[$"{bt.FullName}::{aName}"] = $"{bt.FullName}::{bName}";
                    }
                    else if (inTarget &&
                             bf.IsPrivate && af.IsPrivate &&
                             IsAuthorizedPrivateFieldRename(bt.FullName, bName, aName, authorizedPrivateMemberRenames))
                    {
                        fieldBackMap[$"{bt.FullName}::{aName}"] = $"{bt.FullName}::{bName}";
                    }
                    else
                    {
                        diffs.Add(new IlDiffEntry(bt.FullName, bName, "FieldName", null, bName, aName));
                    }
                }

                if (bf.Attributes != af.Attributes)
                    diffs.Add(new IlDiffEntry(bt.FullName, bName, "FieldAttributes", null, bf.Attributes.ToString(), af.Attributes.ToString()));

                var bSig = bf.Signature?.ToString() ?? "";
                var aSig = NormalizeTypeText(af.Signature?.ToString() ?? "", typeBackMapOrdered);
                if (!string.Equals(bSig, aSig, StringComparison.Ordinal))
                    diffs.Add(new IlDiffEntry(bt.FullName, bName, "FieldSignature", null, bSig, aSig));

                var bFAttrs = FormatCustomAttributes(bf.CustomAttributes);
                var aFAttrs = NormalizeTypeText(FormatCustomAttributes(af.CustomAttributes), typeBackMapOrdered);
                if (!string.Equals(bFAttrs, aFAttrs, StringComparison.Ordinal))
                    diffs.Add(new IlDiffEntry(bt.FullName, bName, "FieldCustomAttributes", null, bFAttrs, aFAttrs));
            }
        }

        var bProps = bt.Properties.Select(FormatProperty).ToList();
        var aProps = at.Properties.Select(p => NormalizeTypeText(FormatProperty(p), typeBackMapOrdered)).ToList();
        if (!bProps.SequenceEqual(aProps, StringComparer.Ordinal))
        {
            diffs.Add(new IlDiffEntry(
                bt.FullName, null, "Properties", null,
                string.Join("; ", bProps), string.Join("; ", aProps)));
        }

        var bEvents = bt.Events.Select(FormatEvent).ToList();
        var aEvents = at.Events.Select(e => NormalizeTypeText(FormatEvent(e), typeBackMapOrdered)).ToList();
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
        IReadOnlyList<AuthorizedParameterRename> authorizedParamRenames,
        IReadOnlySet<string> targetTypeFullNames,
        IReadOnlyList<KeyValuePair<string, string>> typeBackMapOrdered,
        Dictionary<string, string> fieldBackMap,
        Dictionary<string, string> methodBackMap,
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
            var methodLabel = FormatMethodKey(bm);

            checkedMethods++;

            var bKey = FormatMethodKey(bm);
            var aKey = FormatNormalizedMethodKey(bt.FullName, am, typeBackMapOrdered, methodBackMap);
            if (!string.Equals(bKey, aKey, StringComparison.Ordinal))
            {
                diffs.Add(new IlDiffEntry(bt.FullName, methodLabel, "MethodSignature", null, bKey, aKey));
                continue;
            }

            if (bm.Attributes != am.Attributes)
                diffs.Add(new IlDiffEntry(bt.FullName, methodLabel, "MethodAttributes", null, bm.Attributes.ToString(), am.Attributes.ToString()));

            if (bm.ImplAttributes != am.ImplAttributes)
                diffs.Add(new IlDiffEntry(bt.FullName, methodLabel, "MethodImplAttributes", null, bm.ImplAttributes.ToString(), am.ImplAttributes.ToString()));

            var bMAttrs = FormatCustomAttributes(bm.CustomAttributes);
            var aMAttrs = NormalizeTypeText(FormatCustomAttributes(am.CustomAttributes), typeBackMapOrdered);
            if (!string.Equals(bMAttrs, aMAttrs, StringComparison.Ordinal))
                diffs.Add(new IlDiffEntry(bt.FullName, methodLabel, "MethodCustomAttributes", null, bMAttrs, aMAttrs));

            CompareMethodParameters(bt, bm, am, authorizedParamRenames, targetTypeFullNames, typeBackMapOrdered, diffs);
            CompareMethodBody(
                bt.FullName,
                methodLabel,
                bm.CilMethodBody,
                am.CilMethodBody,
                typeBackMapOrdered,
                fieldBackMap,
                methodBackMap,
                diffs,
                ref checkedInstructions);
        }
    }

    private static void CompareMethodParameters(
        TypeDefinition bt,
        MethodDefinition bm,
        MethodDefinition am,
        IReadOnlyList<AuthorizedParameterRename> authorizedParamRenames,
        IReadOnlySet<string> targetTypeFullNames,
        IReadOnlyList<KeyValuePair<string, string>> typeBackMapOrdered,
        List<IlDiffEntry> diffs)
    {
        var methodLabel = FormatMethodKey(bm);
        if (bm.ParameterDefinitions.Count != am.ParameterDefinitions.Count)
        {
            diffs.Add(new IlDiffEntry(
                bt.FullName, methodLabel, "ParameterCount", null,
                bm.ParameterDefinitions.Count.ToString(), am.ParameterDefinitions.Count.ToString()));
            return;
        }

        var methodName = bm.Name?.Value ?? "";
        var paramCount = bm.Parameters.Count;
        var isCompilerGenMethod = IsCompilerGenerated(bm) || IsCompilerGenerated(bt);
        var inTarget = IsTargetOrNestedInTarget(bt.FullName, targetTypeFullNames);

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
            if (!string.Equals(bName, aName, StringComparison.Ordinal))
            {
                var ordinal = bp.Sequence - 1;
                var allowed = authorizedParamRenames.Any(r =>
                    string.Equals(r.ContainingTypeFullName, bt.FullName, StringComparison.Ordinal) &&
                    string.Equals(r.MethodName, methodName, StringComparison.Ordinal) &&
                    r.ParameterCount == paramCount &&
                    r.ParameterOrdinal == ordinal &&
                    string.Equals(r.OldName, bName, StringComparison.Ordinal) &&
                    string.Equals(r.NewName, aName, StringComparison.Ordinal));

                if (!allowed && isCompilerGenMethod && inTarget)
                {
                    allowed = authorizedParamRenames.Any(r =>
                        IsSameOrEnclosingType(r.ContainingTypeFullName, bt.FullName) &&
                        string.Equals(r.OldName, bName, StringComparison.Ordinal) &&
                        string.Equals(r.NewName, aName, StringComparison.Ordinal));
                }

                if (!allowed)
                    diffs.Add(new IlDiffEntry(bt.FullName, methodLabel, "ParameterName", null, bName, aName));
            }

            var bPAttrs = FormatCustomAttributes(bp.CustomAttributes);
            var aPAttrs = NormalizeTypeText(FormatCustomAttributes(ap.CustomAttributes), typeBackMapOrdered);
            if (!string.Equals(bPAttrs, aPAttrs, StringComparison.Ordinal))
                diffs.Add(new IlDiffEntry(bt.FullName, methodLabel, "ParameterCustomAttributes", null, bPAttrs, aPAttrs));
        }
    }

    private static void CompareMethodBody(
        string typeName,
        string methodLabel,
        CilMethodBody? beforeBody,
        CilMethodBody? afterBody,
        IReadOnlyList<KeyValuePair<string, string>> typeBackMapOrdered,
        Dictionary<string, string> fieldBackMap,
        Dictionary<string, string> methodBackMap,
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
                var aType = NormalizeTypeText(afterBody.LocalVariables[i].VariableType.ToString(), typeBackMapOrdered);
                if (!string.Equals(bType, aType, StringComparison.Ordinal))
                    diffs.Add(new IlDiffEntry(typeName, methodLabel, $"LocalVariable[{i}]", null, bType, aType));
            }
        }

        var beforeOffsets = BuildOffsetToIndexMap(beforeBody.Instructions);
        var afterOffsets = BuildOffsetToIndexMap(afterBody.Instructions);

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
                var bh = FormatExceptionHandler(beforeBody.ExceptionHandlers[i], beforeOffsets);
                var ah = NormalizeTypeText(FormatExceptionHandler(afterBody.ExceptionHandlers[i], afterOffsets), typeBackMapOrdered);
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

            var bOp = FormatInstruction(bi, beforeOffsets, null, null, null);
            var aOp = FormatInstruction(ai, afterOffsets, typeBackMapOrdered, fieldBackMap, methodBackMap);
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

    private static Dictionary<int, int> BuildOffsetToIndexMap(CilInstructionCollection instructions)
    {
        var map = new Dictionary<int, int>(instructions.Count + 1);
        for (var i = 0; i < instructions.Count; i++)
            map[instructions[i].Offset] = i;

        if (instructions.Count > 0)
        {
            var last = instructions[^1];
            map[last.Offset + last.Size] = instructions.Count;
        }
        else
        {
            map[0] = 0;
        }

        return map;
    }

    private static string FormatExceptionHandler(CilExceptionHandler h, Dictionary<int, int> offsets) =>
        $"{h.HandlerType}|try=[{ResolveLabel(h.TryStart, offsets)},{ResolveLabel(h.TryEnd, offsets)})" +
        $"|handler=[{ResolveLabel(h.HandlerStart, offsets)},{ResolveLabel(h.HandlerEnd, offsets)})" +
        $"|filter={ResolveLabel(h.FilterStart, offsets)}|catch={h.ExceptionType?.FullName ?? ""}";

    private static string ResolveLabel(ICilLabel? label, Dictionary<int, int> offsets)
    {
        if (label is null)
            return "none";
        return offsets.TryGetValue(label.Offset, out var idx) ? $"#{idx}" : $"off:0x{label.Offset:X}";
    }

    private static string FormatInstruction(
        CilInstruction instr,
        Dictionary<int, int> offsets,
        IReadOnlyList<KeyValuePair<string, string>>? typeBackMapOrdered,
        Dictionary<string, string>? fieldBackMap,
        Dictionary<string, string>? methodBackMap)
    {
        var opCode = instr.OpCode.Code.ToString();
        var operand = FormatOperand(instr.Operand, offsets, typeBackMapOrdered, fieldBackMap, methodBackMap);
        return string.IsNullOrEmpty(operand) ? opCode : $"{opCode} {operand}";
    }

    private static string FormatOperand(
        object? operand,
        Dictionary<int, int> offsets,
        IReadOnlyList<KeyValuePair<string, string>>? typeBackMapOrdered,
        Dictionary<string, string>? fieldBackMap,
        Dictionary<string, string>? methodBackMap) =>
        operand switch
        {
            null => "",
            sbyte v => $"i8:{v}",
            byte v => $"u8:{v}",
            short v => $"i16:{v}",
            ushort v => $"u16:{v}",
            int v => $"i32:{v}",
            uint v => $"u32:{v}",
            long v => $"i64:{v}",
            ulong v => $"u64:{v}",
            float v => $"f32:0x{BitConverter.SingleToInt32Bits(v):X8}",
            double v => $"f64:0x{BitConverter.DoubleToInt64Bits(v):X16}",
            string s => $"str:{s}",
            CilLocalVariable lv => $"loc:{lv.Index}",
            Parameter p => $"arg:{p.MethodSignatureIndex}",
            ICilLabel label => $"br:{ResolveLabel(label, offsets)}",
            IList<ICilLabel> labels => $"switch:[{string.Join(",", labels.Select(l => ResolveLabel(l, offsets)))}]",
            IFieldDescriptor field => FormatFieldOperand(field, typeBackMapOrdered, fieldBackMap),
            MethodSpecification mspec => FormatMethodSpecOperand(mspec, typeBackMapOrdered, methodBackMap),
            IMethodDescriptor method => FormatMethodOperand(method, typeBackMapOrdered, methodBackMap),
            ITypeDescriptor type => $"type:{NormalizeTypeText(type.FullName, typeBackMapOrdered)}",
            StandAloneSignature sas => $"sig:{NormalizeTypeText(sas.Signature?.ToString() ?? "", typeBackMapOrdered)}",
            _ => operand.ToString() ?? "",
        };

    private static string FormatFieldOperand(
        IFieldDescriptor field,
        IReadOnlyList<KeyValuePair<string, string>>? typeBackMapOrdered,
        Dictionary<string, string>? fieldBackMap)
    {
        var declType = NormalizeTypeText(field.DeclaringType?.FullName ?? "", typeBackMapOrdered);
        var name = field.Name?.Value ?? "";
        var sig = NormalizeTypeText(field.Signature?.ToString() ?? "", typeBackMapOrdered);
        var key = $"{declType}::{name}";
        if (fieldBackMap is not null)
        {
            if (fieldBackMap.TryGetValue(key, out var mapped))
            {
                key = mapped;
            }
            else if (field.DeclaringType is TypeSpecification { Signature: GenericInstanceTypeSignature genInst, } &&
                     genInst.GenericType.FullName is { Length: > 0 } rawGenericDef)
            {
                var genericDefFullName = NormalizeTypeText(rawGenericDef, typeBackMapOrdered);
                if (fieldBackMap.TryGetValue($"{genericDefFullName}::{name}", out var genericMapped))
                {
                    var sep = genericMapped.LastIndexOf("::", StringComparison.Ordinal);
                    var mappedName = sep >= 0 ? genericMapped[(sep + 2)..] : genericMapped;
                    key = $"{declType}::{mappedName}";
                }
            }
        }

        return $"field:{key}:{sig}";
    }

    private static string FormatMethodOperand(
        IMethodDescriptor method,
        IReadOnlyList<KeyValuePair<string, string>>? typeBackMapOrdered,
        Dictionary<string, string>? methodBackMap)
    {
        var declType = NormalizeTypeText(method.DeclaringType?.FullName ?? "", typeBackMapOrdered);
        var name = method.Name?.Value ?? "";
        var sig = NormalizeTypeText(method.Signature?.ToString() ?? "", typeBackMapOrdered);
        var genericArity = method is MethodDefinition md ? md.GenericParameters.Count : method.Signature?.GenericParameterCount ?? 0;
        name = ResolveMappedMethodName(method.DeclaringType, declType, name, genericArity, sig, typeBackMapOrdered, methodBackMap);
        return $"method:{declType}::{name}{sig}";
    }

    private static string FormatMethodSpecOperand(
        MethodSpecification mspec,
        IReadOnlyList<KeyValuePair<string, string>>? typeBackMapOrdered,
        Dictionary<string, string>? methodBackMap)
    {
        var m = mspec.Method;
        var declType = NormalizeTypeText(m?.DeclaringType?.FullName ?? "", typeBackMapOrdered);
        var name = m?.Name?.Value ?? "";
        var sig = NormalizeTypeText(m?.Signature?.ToString() ?? "", typeBackMapOrdered);
        var genericArity = mspec.Signature?.TypeArguments.Count ?? 0;
        if (m is not null)
            name = ResolveMappedMethodName(m.DeclaringType, declType, name, genericArity, sig, typeBackMapOrdered, methodBackMap);

        var args = mspec.Signature is not null
            ? $"<{string.Join(",", mspec.Signature.TypeArguments.Select(t => NormalizeTypeText(t.FullName, typeBackMapOrdered)))}>"
            : "";
        return $"mspec:{declType}::{name}{args}{sig}";
    }

    private static string ResolveMappedMethodName(
        ITypeDescriptor? declaringType,
        string normalizedDeclType,
        string name,
        int genericArity,
        string normalizedSig,
        IReadOnlyList<KeyValuePair<string, string>>? typeBackMapOrdered,
        Dictionary<string, string>? methodBackMap)
    {
        if (methodBackMap is null || methodBackMap.Count == 0)
            return name;

        var key = FormatMethodMapKey(normalizedDeclType, name, genericArity, normalizedSig);
        if (methodBackMap.TryGetValue(key, out var mapped))
            return mapped;

        if (declaringType is TypeSpecification { Signature: GenericInstanceTypeSignature genInst, } &&
            genInst.GenericType.FullName is { Length: > 0 } rawGenericDef)
        {
            var genericDefFullName = NormalizeTypeText(rawGenericDef, typeBackMapOrdered);
            var genericKey = FormatMethodMapKey(genericDefFullName, name, genericArity, normalizedSig);
            if (methodBackMap.TryGetValue(genericKey, out var genericMapped))
                return genericMapped;
        }

        return name;
    }

    private static string NormalizeTypeText(string text, IReadOnlyList<KeyValuePair<string, string>>? typeBackMapOrdered)
    {
        if (string.IsNullOrEmpty(text) || typeBackMapOrdered is null || typeBackMapOrdered.Count == 0)
            return text;

        var result = text;
        foreach (var (afterName, beforeName) in typeBackMapOrdered)
        {
            if (result.Contains(afterName, StringComparison.Ordinal))
                result = result.Replace(afterName, beforeName, StringComparison.Ordinal);
        }

        return result;
    }

    private static bool IsAuthorizedPrivateFieldRename(
        string typeFullName,
        string beforeName,
        string afterName,
        IReadOnlyList<AuthorizedPrivateMemberRename> authorized)
    {
        foreach (var r in authorized)
        {
            if (string.Equals(r.Kind, "field", StringComparison.Ordinal) &&
                string.Equals(r.ContainingTypeFullName, typeFullName, StringComparison.Ordinal) &&
                string.Equals(r.OldName, beforeName, StringComparison.Ordinal) &&
                string.Equals(r.NewName, afterName, StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    private static bool IsAuthorizedPrivateMethodRename(
        string typeFullName,
        MethodDefinition beforeMethod,
        string afterName,
        IReadOnlyList<AuthorizedPrivateMemberRename> authorized)
    {
        var beforeName = beforeMethod.Name?.Value ?? "";
        var paramCount = beforeMethod.Parameters.Count;
        var genericArity = beforeMethod.GenericParameters.Count;

        foreach (var r in authorized)
        {
            if (string.Equals(r.Kind, "method", StringComparison.Ordinal) &&
                string.Equals(r.ContainingTypeFullName, typeFullName, StringComparison.Ordinal) &&
                string.Equals(r.OldName, beforeName, StringComparison.Ordinal) &&
                string.Equals(r.NewName, afterName, StringComparison.Ordinal) &&
                r.ParameterCount == paramCount &&
                r.GenericArity == genericArity)
            {
                return true;
            }
        }

        return false;
    }

    private static bool IsAuthorizedCompilerGeneratedMethodRename(
        string typeFullName,
        string beforeName,
        string afterName,
        IReadOnlyList<AuthorizedPrivateMemberRename> authorized)
    {
        foreach (var r in authorized)
        {
            if (!string.Equals(r.Kind, "method", StringComparison.Ordinal))
                continue;
            if (!IsSameOrEnclosingType(r.ContainingTypeFullName, typeFullName))
                continue;

            var oldPrefix = $"<{r.OldName}>";
            if (!beforeName.StartsWith(oldPrefix, StringComparison.Ordinal))
                continue;

            var suffix = beforeName[oldPrefix.Length..];
            if ((suffix.StartsWith("b__", StringComparison.Ordinal) ||
                 suffix.StartsWith("g__", StringComparison.Ordinal)) &&
                string.Equals(afterName, $"<{r.NewName}>{suffix}", StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    private static string FormatMethodMapKey(string typeFullName, string methodName, int genericArity, string normalizedSig) =>
        $"{typeFullName}::{methodName}`{genericArity}{normalizedSig}";

    private static string FormatNormalizedMethodKey(
        string beforeTypeFullName,
        MethodDefinition afterMethod,
        IReadOnlyList<KeyValuePair<string, string>> typeBackMapOrdered,
        Dictionary<string, string> methodBackMap)
    {
        var aName = afterMethod.Name?.Value ?? "";
        var aSig = NormalizeTypeText(afterMethod.Signature?.ToString() ?? "", typeBackMapOrdered);
        var arity = afterMethod.GenericParameters.Count;
        if (methodBackMap.TryGetValue(FormatMethodMapKey(beforeTypeFullName, aName, arity, aSig), out var mappedName))
            aName = mappedName;
        return $"{aName}`{arity}{aSig}";
    }

    private static bool IsAuthorizedLiftedFieldRename(
        string compilerGenTypeFullName,
        string beforeName,
        string afterName,
        IReadOnlyList<AuthorizedLiftedLocalRename> authorized)
    {
        foreach (var r in authorized)
        {
            if (!IsSameOrEnclosingType(r.EnclosingTypeFullName, compilerGenTypeFullName))
                continue;

            if (string.Equals(beforeName, r.OldName, StringComparison.Ordinal) &&
                string.Equals(afterName, r.NewName, StringComparison.Ordinal))
            {
                return true;
            }

            if (string.Equals(beforeName, $"<>3__{r.OldName}", StringComparison.Ordinal) &&
                string.Equals(afterName, $"<>3__{r.NewName}", StringComparison.Ordinal))
            {
                return true;
            }

            if (string.Equals(beforeName, $"<{r.OldName}>P", StringComparison.Ordinal) &&
                string.Equals(afterName, $"<{r.NewName}>P", StringComparison.Ordinal))
            {
                return true;
            }

            var oldPrefix = $"<{r.OldName}>5__";
            if (beforeName.StartsWith(oldPrefix, StringComparison.Ordinal))
            {
                var suffix = beforeName[oldPrefix.Length..];
                if (string.Equals(afterName, $"<{r.NewName}>5__{suffix}", StringComparison.Ordinal))
                    return true;
            }
        }

        return false;
    }

    private static bool IsTargetOrNestedInTarget(string typeFullName, IReadOnlySet<string> targetTypes)
    {
        foreach (var target in targetTypes)
        {
            if (IsSameOrEnclosingType(target, typeFullName))
                return true;
        }

        return false;
    }

    private static bool IsSameOrEnclosingType(string enclosingFullName, string candidateFullName) =>
        string.Equals(candidateFullName, enclosingFullName, StringComparison.Ordinal) ||
        candidateFullName.StartsWith($"{enclosingFullName}+", StringComparison.Ordinal);

    private static bool IsCompilerGenerated(IHasCustomAttribute target) =>
        target.CustomAttributes.Any(ca =>
            string.Equals(ca.Constructor?.DeclaringType?.FullName,
                "System.Runtime.CompilerServices.CompilerGeneratedAttribute", StringComparison.Ordinal));

    private static string FormatMethodKey(MethodDefinition m) =>
        $"{m.Name}`{m.GenericParameters.Count}{m.Signature}";

    private static string FormatProperty(PropertyDefinition p) =>
        $"{p.Name}:{p.Attributes}:{p.Signature}:get={p.GetMethod?.Name}:set={p.SetMethod?.Name}:ca={FormatCustomAttributes(p.CustomAttributes)}";

    private static string FormatEvent(EventDefinition e) =>
        $"{e.Name}:{e.Attributes}:{e.EventType?.FullName}:add={e.AddMethod?.Name}:rem={e.RemoveMethod?.Name}:ca={FormatCustomAttributes(e.CustomAttributes)}";

    private static string FormatCustomAttributes(IList<CustomAttribute> attrs)
    {
        if (attrs.Count == 0)
            return "";
        return string.Join("|", attrs.Select(FormatCustomAttribute).OrderBy(x => x, StringComparer.Ordinal));
    }

    private static string FormatCustomAttribute(CustomAttribute ca)
    {
        var ctor = $"{ca.Constructor?.DeclaringType?.FullName}::{ca.Constructor?.Name}{ca.Constructor?.Signature}";
        if (ca.Signature is null)
            return ctor;
        var fixedArgs = string.Join(",", ca.Signature.FixedArguments.Select(a => a.ToString()));
        var namedArgs = string.Join(",", ca.Signature.NamedArguments.Select(a => $"{a.MemberName}={a.Argument}"));
        return $"{ctor}({fixedArgs};{namedArgs})";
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
