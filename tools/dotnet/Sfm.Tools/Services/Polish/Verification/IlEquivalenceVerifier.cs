using System.Security.Cryptography;
using System.Text;
using AsmResolver.DotNet;
using AsmResolver.DotNet.Code.Cil;
using AsmResolver.PE;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

namespace Sfm.Tools.Services.Polish.Verification;

internal sealed class IlEquivalenceVerifier
{
    private const int MaxDiffs = 50;
    private static readonly string BaselineCacheDir = Path.Combine(Path.GetTempPath(), "sfm-polish-baseline-cache");

    public IlVerificationResult Verify(
        CSharpCompilation beforeCompilation,
        IReadOnlyList<(SyntaxTree OriginalTree, string ModifiedSource)> edits,
        CSharpParseOptions parseOptions,
        IReadOnlyList<AuthorizedParameterRename> authorizedParamRenames,
        IReadOnlyList<AuthorizedLiftedLocalRename> authorizedLiftedRenames,
        IReadOnlySet<string> targetTypeFullNames,
        IReadOnlyList<AuthorizedPrivateMemberRename>? authorizedPrivateMemberRenames = null,
        bool scopeToTargetTypes = false)
    {
        var afterCompilation = beforeCompilation;
        var parsedEdits = new List<(SyntaxTree OriginalTree, SyntaxTree ModifiedTree)>(edits.Count);
        foreach (var (originalTree, modifiedSource) in edits)
        {
            var modifiedTree = CSharpSyntaxTree.ParseText(
                modifiedSource,
                parseOptions,
                path: originalTree.FilePath,
                encoding: originalTree.Encoding);
            parsedEdits.Add((originalTree, modifiedTree));
            afterCompilation = afterCompilation.ReplaceSyntaxTree(originalTree, modifiedTree);
        }

        // Comments-only fast path: if every edited tree has identical non-trivia tokens and zero parse errors,
        // the emitted IL is mathematically guaranteed to be identical to the baseline assembly.
        if (authorizedParamRenames.Count == 0 &&
            authorizedLiftedRenames.Count == 0 &&
            (authorizedPrivateMemberRenames is null || authorizedPrivateMemberRenames.Count == 0) &&
            AreAllEditsTriviaOnly(parsedEdits))
        {
            var baselineErrors = VerifyBaselineCompiles(beforeCompilation);
            return new IlVerificationResult(baselineErrors.Count == 0, baselineErrors, [], 0, 0, 0);
        }

        return VerifyCompilations(
            beforeCompilation,
            afterCompilation,
            authorizedParamRenames,
            authorizedLiftedRenames,
            targetTypeFullNames,
            authorizedPrivateMemberRenames,
            scopeToTargetTypes);
    }

    public List<string> VerifyBaselineCompiles(CSharpCompilation beforeCompilation)
    {
        var compileErrors = new List<string>();
        TryGetOrEmitBaselineAssembly(beforeCompilation, compileErrors);
        return compileErrors;
    }

    private static bool AreAllEditsTriviaOnly(IReadOnlyList<(SyntaxTree OriginalTree, SyntaxTree ModifiedTree)> edits)
    {
        foreach (var (originalTree, modifiedTree) in edits)
        {
            if (modifiedTree.GetDiagnostics().Any(d => d.Severity == DiagnosticSeverity.Error))
                return false;

            using var origEnum = originalTree.GetRoot().DescendantTokens().GetEnumerator();
            using var modEnum = modifiedTree.GetRoot().DescendantTokens().GetEnumerator();

            while (true)
            {
                var hasOrig = origEnum.MoveNext();
                var hasMod = modEnum.MoveNext();
                if (hasOrig != hasMod)
                    return false;
                if (!hasOrig)
                    break;

                var origToken = origEnum.Current;
                var modToken = modEnum.Current;
                if (origToken.RawKind != modToken.RawKind ||
                    !string.Equals(origToken.Text, modToken.Text, StringComparison.Ordinal))
                {
                    return false;
                }
            }
        }

        return true;
    }

    private static IlVerificationResult VerifyCompilations(
        CSharpCompilation beforeCompilation,
        CSharpCompilation afterCompilation,
        IReadOnlyList<AuthorizedParameterRename> authorizedParamRenames,
        IReadOnlyList<AuthorizedLiftedLocalRename> authorizedLiftedRenames,
        IReadOnlySet<string> targetTypeFullNames,
        IReadOnlyList<AuthorizedPrivateMemberRename>? authorizedPrivateMemberRenames = null,
        bool scopeToTargetTypes = false)
    {
        var compileErrors = new List<string>();

        var beforeBytes = TryGetOrEmitBaselineAssembly(beforeCompilation, compileErrors);
        if (beforeBytes is null)
            return new IlVerificationResult(false, compileErrors, [], 0, 0, 0);

        var afterBytes = TryEmitAssembly(afterCompilation, "after", compileErrors);
        if (afterBytes is null)
            return new IlVerificationResult(false, compileErrors, [], 0, 0, 0);

        var searchDirs = beforeCompilation.References
            .OfType<PortableExecutableReference>()
            .Select(static r => r.FilePath)
            .Where(static p => !string.IsNullOrEmpty(p))
            .Select(static p => Path.GetDirectoryName(p!))
            .Where(static d => !string.IsNullOrEmpty(d))
            .Select(static d => d!)
            .Distinct(StringComparer.Ordinal)
            .ToArray();

        var beforeModule = LoadModuleWithReferences(beforeBytes, searchDirs);
        var afterModule = LoadModuleWithReferences(afterBytes, searchDirs);

        var effectivePrivateRenames = authorizedPrivateMemberRenames ?? [];
        var effectiveScopeToTargets = scopeToTargetTypes &&
                                      effectivePrivateRenames.Count == 0 &&
                                      targetTypeFullNames.Count > 0;

        return CompareModules(
            beforeModule,
            afterModule,
            authorizedParamRenames,
            authorizedLiftedRenames,
            targetTypeFullNames,
            effectivePrivateRenames,
            effectiveScopeToTargets);
    }

    private static byte[]? TryGetOrEmitBaselineAssembly(CSharpCompilation compilation, List<string> compileErrors)
    {
        string? cachePath;
        try
        {
            var key = ComputeBaselineCacheKey(compilation);
            cachePath = Path.Combine(BaselineCacheDir, $"baseline-{key}.dll");
            if (File.Exists(cachePath))
                return File.ReadAllBytes(cachePath);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            cachePath = null;
        }

        var emitted = TryEmitAssembly(compilation, "before", compileErrors);
        if (emitted is null || cachePath is null)
            return emitted;

        try
        {
            Directory.CreateDirectory(BaselineCacheDir);
            var tempPath = $"{cachePath}.{Guid.NewGuid():N}.tmp";
            File.WriteAllBytes(tempPath, emitted);
            File.Move(tempPath, cachePath, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Best-effort cache write; compilation result is still valid.
        }

        return emitted;
    }

    private static string ComputeBaselineCacheKey(CSharpCompilation compilation)
    {
        using var hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);

        void Feed(string value)
        {
            var bytes = Encoding.UTF8.GetBytes(value);
            hasher.AppendData(bytes);
            hasher.AppendData([0]);
        }

        Feed("v1");
        Feed(compilation.AssemblyName ?? "");
        Feed(compilation.LanguageVersion.ToString());
        Feed(compilation.Options.AllowUnsafe.ToString());
        Feed(compilation.Options.OptimizationLevel.ToString());

        foreach (var reference in compilation.References
                     .OfType<PortableExecutableReference>()
                     .Select(r => r.FilePath ?? "")
                     .OrderBy(p => p, StringComparer.Ordinal))
        {
            Feed(reference);
            if (!string.IsNullOrEmpty(reference) && File.Exists(reference))
            {
                var info = new FileInfo(reference);
                Feed($"{info.Length}:{info.LastWriteTimeUtc.Ticks}");
            }
        }

        foreach (var tree in compilation.SyntaxTrees.OrderBy(t => t.FilePath, StringComparer.Ordinal))
        {
            Feed(tree.FilePath);
            if (tree.Options is CSharpParseOptions csharpOpts)
            {
                Feed(csharpOpts.LanguageVersion.ToString());
                foreach (var sym in csharpOpts.PreprocessorSymbolNames.OrderBy(s => s, StringComparer.Ordinal))
                    Feed(sym);
            }

            var contentHash = tree.GetText().GetContentHash();
            hasher.AppendData(contentHash.AsSpan());
            hasher.AppendData([0]);
        }

        return Convert.ToHexString(hasher.GetHashAndReset()).ToLowerInvariant()[..32];
    }

    private static ModuleDefinition LoadModuleWithReferences(byte[] bytes, string[] searchDirs)
    {
        var image = PEImage.FromBytes(bytes);
        var context = new RuntimeContext(image, searchDirectories: searchDirs);
        return context.LoadAssembly(image).ManifestModule
               ?? throw new InvalidDataException("Compiled assembly has no manifest module.");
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
        IReadOnlyList<AuthorizedPrivateMemberRename> authorizedPrivateMemberRenames,
        bool scopeToTargetTypes)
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

        var candidateTypeNames = scopeToTargetTypes
            ? beforeTypes.Keys.Where(mapping.IsTargetOrNestedInTarget)
            : beforeTypes.Keys;

        var orderedTypeNames = candidateTypeNames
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
