using System.Text.Json;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Sfm.Tools.Services.Mono;
using Sfm.Tools.Services.Reconstruction.Analysis;
using Sfm.Tools.Services.Roslyn;

namespace Sfm.Tools.Services.Reconstruction.Verification;

internal sealed class MonoFactsVerifier
{
    public (List<string> Mismatches, List<string> Warnings) Verify(
        MonoTypeFacts facts,
        CSharpCompilation compilation,
        SyntaxTree syntaxTree,
        string assembly = "Assembly-CSharp")
    {
        var mismatches = new List<string>();
        var warnings = new List<string>();
        var model = compilation.GetSemanticModel(syntaxTree);
        var root = syntaxTree.GetRoot();
        var targetSymbol = compilation.Assembly.GetTypeByMetadataName(TypeNameHelper.ToMetadataName(facts.FullType));
        if (targetSymbol is null)
            return (mismatches, warnings);

        var strippedFullType = TypeNameHelper.StripGenericArgs(facts.FullType);
        var shadowedFullName = CandidateCompiler.GetShadowedFullName(facts.FullType);

        var referencedCallees = new HashSet<string>(StringComparer.Ordinal);
        var stringLiterals = new HashSet<string>(StringComparer.Ordinal);
        CandidateCalleeCollector.Collect(
            root,
            model,
            shadowedFullName,
            strippedFullType,
            referencedCallees,
            stringLiterals,
            walkAllOverridesAndInterfaces: true);

        // Build candidate type tree and auto-property / event lookup index
        var ownTypeTree = new Dictionary<string, INamedTypeSymbol>(StringComparer.Ordinal);
        RoslynSymbolHelper.CollectTypeTree(targetSymbol, shadowedFullName, strippedFullType, ownTypeTree);
        var memberAccessors = OwnMemberAccessorIndex.Build(ownTypeTree);

        // Class-wide C# facts via CSharpFactExtractor
        var classWideCs = new CSharpFactsBag();
        CSharpFactExtractor.CollectFromNode(
            root, model, compilation, shadowedFullName, strippedFullType, classWideCs, null,
            includeUnityKnownConstants: false);

        // Per-method C# facts cache with BFS inlining (depth 3) and constructor field/property initializers
        var methodFactsCache = new PerMethodCSharpFactsCache(
            compilation, syntaxTree, model, shadowedFullName, strippedFullType, includeUnityKnownConstants: false);

        var checkedCallees = new HashSet<string>(StringComparer.Ordinal);
        var checkedStrings = new HashSet<string>(StringComparer.Ordinal);
        var reportedMismatches = new HashSet<string>(StringComparer.Ordinal);
        var reportedWarnings = new HashSet<string>(StringComparer.Ordinal);
        var matchedCandidateSymbols = new HashSet<IMethodSymbol>(SymbolEqualityComparer.Default);
        var unmatchedObfuscatedFieldReads = new HashSet<(string DeclaringTypeFull, string LogicalName)>();
        var hasUnmatchedObfuscatedMethods = false;

        foreach (var method in facts.Methods)
        {
            // 1. Callees (class-wide, matching NativeFactsVerifier semantics)
            foreach (var callee in method.Callees)
            {
                if (callee.IsPrivateScopeOrObfuscatedHelper)
                    continue;

                if (CalleeNormalizer.TryNormalize(callee.TypeFull, callee.MethodName, requireValidCSharpNames: true) is not { } normalized)
                    continue;

                if (!checkedCallees.Add(normalized.FullKey))
                    continue;

                if (!referencedCallees.Contains(normalized.FullKey) &&
                    !referencedCallees.Contains(normalized.ShortKey) &&
                    !RoslynSymbolHelper.IsInaccessibleExternalCall(
                        compilation, targetSymbol, strippedFullType,
                        normalized.TypePart, normalized.MethodPart, assembly,
                        CandidateCompiler.CandidateAssemblyName))
                {
                    mismatches.Add($"Missing CIL call '{normalized.FullKey}' (observed in {method.DeclaringFullType}.{method.MethodName}).");
                }
            }

            // 2. String literals (class-wide)
            foreach (var str in method.Strings)
            {
                if (string.IsNullOrEmpty(str) || !checkedStrings.Add(str))
                    continue;

                if (!stringLiterals.Contains(str))
                {
                    mismatches.Add(
                        $"Missing CIL string literal {JsonSerializer.Serialize(str)} (observed in {method.DeclaringFullType}.{method.MethodName}).");
                }
            }

            // 3. Own-type field writes (hard gate) and reads (warning, plus hard gate for obfuscated helpers)
            CSharpFactsBag? perMethodCs = null;
            if (!method.IsCompilerGeneratedOwner &&
                !method.IsCompilerGeneratedMethod &&
                ownTypeTree.TryGetValue(method.DeclaringFullType, out var declSym))
            {
                perMethodCs = methodFactsCache.GetMethodWithInlining(
                    declSym,
                    method.MethodName,
                    method.ParamCount,
                    out var matchedSymbols,
                    allowOverloadFallback: false);
                foreach (var sym in matchedSymbols)
                    matchedCandidateSymbols.Add(sym);
            }

            var canCheckPerMethod = perMethodCs is not null;
            var isUnmatchedObfuscatedMethod = !canCheckPerMethod &&
                                              !method.IsCompilerGeneratedOwner &&
                                              !method.IsCompilerGeneratedMethod &&
                                              !TypeNameHelper.IsValidCSharpMethodName(method.MethodName);
            if (isUnmatchedObfuscatedMethod)
                hasUnmatchedObfuscatedMethods = true;

            foreach (var fa in method.FieldAccesses)
            {
                if (!ownTypeTree.ContainsKey(fa.DeclaringTypeFull))
                    continue;

                if (fa.IsWrite)
                {
                    var satisfiedByAutoAccessor = memberAccessors.IsWriteSatisfiedByAutoAccessor(
                        method.MethodName, fa.LogicalName, fa.IsBackingField, fa.DeclaringTypeFull);

                    var writtenInMethod = canCheckPerMethod
                        ? perMethodCs!.FieldWrites.Contains((fa.DeclaringTypeFull, fa.LogicalName))
                        : classWideCs.FieldWrites.Contains((fa.DeclaringTypeFull, fa.LogicalName));

                    if (!satisfiedByAutoAccessor && !writtenInMethod)
                    {
                        var key = canCheckPerMethod
                            ? $"write:{method.DeclaringFullType}.{method.MethodName}:{fa.DeclaringTypeFull}.{fa.LogicalName}"
                            : $"write:class:{fa.DeclaringTypeFull}.{fa.LogicalName}";
                        if (reportedMismatches.Add(key))
                        {
                            var backingNote = fa.IsBackingField ? " (auto-property backing field)" : "";
                            mismatches.Add(
                                $"Missing CIL field write to '{fa.DeclaringTypeFull}.{fa.LogicalName}'{backingNote} in '{method.MethodName}' (observed in {method.DeclaringFullType}.{method.MethodName}).");
                        }
                    }
                }

                if (fa.IsRead && isUnmatchedObfuscatedMethod &&
                    !fa.IsBackingField &&
                    TypeNameHelper.IsValidCSharpIdentifier(fa.LogicalName))
                {
                    unmatchedObfuscatedFieldReads.Add((fa.DeclaringTypeFull, fa.LogicalName));
                }

                if (fa.IsRead && canCheckPerMethod)
                {
                    var satisfiedByAutoAccessor = memberAccessors.IsReadSatisfiedByAutoAccessor(
                        method.MethodName, fa.LogicalName, fa.IsBackingField, fa.DeclaringTypeFull);

                    var readInMethod = perMethodCs!.FieldReads.Contains((fa.DeclaringTypeFull, fa.LogicalName));
                    if (!satisfiedByAutoAccessor && !readInMethod)
                    {
                        var warnKey = $"read:{method.DeclaringFullType}.{method.MethodName}:{fa.DeclaringTypeFull}.{fa.LogicalName}";
                        if (reportedWarnings.Add(warnKey))
                        {
                            warnings.Add(
                                $"CIL field read of '{fa.DeclaringTypeFull}.{fa.LogicalName}' not observed in C# method '{method.MethodName}' (verify no wrong sibling field or dropped branch).");
                        }
                    }
                }
            }

            // 4. Float/double constants (class-wide, exact same tolerances as SemanticFactVerifier)
            foreach (var fc in method.FloatConstants)
            {
                if (FloatConstantMatcher.IsTrivialOrNoiseFloat(fc.Value))
                    continue;

                if (!FloatConstantMatcher.MatchesFloat(fc.Value, fc.NBytes, classWideCs, []))
                {
                    var bits = fc.NBytes == 4
                        ? $"0x{BitConverter.SingleToUInt32Bits((float)fc.Value):X8}"
                        : $"0x{BitConverter.DoubleToUInt64Bits(fc.Value):X16}";
                    var key = $"float:{bits}:{fc.NBytes}";
                    if (reportedMismatches.Add(key))
                    {
                        mismatches.Add(
                            $"Missing CIL float constant {fc.Value:G9} ({bits}, {fc.NBytes}B) (observed in {method.DeclaringFullType}.{method.MethodName}).");
                    }
                }
            }

            // 5. Catch handler parity
            if (method.CatchCount > 0)
            {
                var hasCatch = canCheckPerMethod ? perMethodCs!.CatchCount > 0 : classWideCs.CatchCount > 0;
                if (!hasCatch)
                {
                    var key = canCheckPerMethod
                        ? $"catch:{method.DeclaringFullType}.{method.MethodName}"
                        : $"catch:token:{method.MetadataToken}";
                    if (reportedMismatches.Add(key))
                    {
                        mismatches.Add(
                            $"CIL method '{method.MethodName}' has {method.CatchCount} catch handler(s), but C# code has no try/catch block.");
                    }
                }
            }
        }

        if (hasUnmatchedObfuscatedMethods)
        {
            VerifyUnmatchedObfuscatedHelpers(
                root,
                model,
                ownTypeTree,
                shadowedFullName,
                strippedFullType,
                methodFactsCache,
                matchedCandidateSymbols,
                classWideCs,
                unmatchedObfuscatedFieldReads,
                reportedMismatches,
                mismatches);
        }

        return (mismatches, warnings);
    }

    private static void VerifyUnmatchedObfuscatedHelpers(
        SyntaxNode root,
        SemanticModel model,
        Dictionary<string, INamedTypeSymbol> ownTypeTree,
        string shadowedFullName,
        string strippedFullType,
        PerMethodCSharpFactsCache methodFactsCache,
        HashSet<IMethodSymbol> matchedCandidateSymbols,
        CSharpFactsBag classWideCs,
        HashSet<(string DeclaringTypeFull, string LogicalName)> unmatchedObfuscatedFieldReads,
        HashSet<string> reportedMismatches,
        List<string> mismatches)
    {
        var unmatchedCandidateReads = new HashSet<(string DeclaringTypeFull, string LogicalName)>();
        var hasUnmatchedCandidateMethods = false;
        foreach (var sym in ownTypeTree.Values)
        {
            foreach (var candidateMethod in sym.GetMembers().OfType<IMethodSymbol>())
            {
                if (candidateMethod.IsImplicitlyDeclared ||
                    candidateMethod.MethodKind is MethodKind.Constructor or MethodKind.StaticConstructor)
                {
                    continue;
                }

                var orig = candidateMethod.OriginalDefinition;
                if (matchedCandidateSymbols.Contains(orig))
                    continue;

                hasUnmatchedCandidateMethods = true;
                unmatchedCandidateReads.UnionWith(methodFactsCache.GetSingleMethodFacts(orig).FieldReads);
            }
        }

        var effectiveReads = hasUnmatchedCandidateMethods ? unmatchedCandidateReads : classWideCs.FieldReads;
        foreach (var (declType, fieldName) in unmatchedObfuscatedFieldReads)
        {
            if (effectiveReads.Contains((declType, fieldName)))
                continue;

            var mismatchKey = $"obf-read:{declType}.{fieldName}";
            if (reportedMismatches.Add(mismatchKey))
            {
                mismatches.Add(
                    $"Missing CIL field read of '{declType}.{fieldName}' in reconstructed obfuscated helper method(s) " +
                    $"(original CIL reads '{fieldName}' inside an obfuscated helper; verify no dropped guard/branch such as 'if ({fieldName})').");
            }
        }

        var ownSymbols = new HashSet<INamedTypeSymbol>(ownTypeTree.Values, SymbolEqualityComparer.Default);
        foreach (var methodDecl in root.DescendantNodes().OfType<MethodDeclarationSyntax>())
        {
            if (methodDecl.Body is null && methodDecl.ExpressionBody is null)
                continue;
            if (model.GetDeclaredSymbol(methodDecl) is not { } methodSym)
                continue;
            if (!ownSymbols.Contains(methodSym.ContainingType))
                continue;
            if (methodSym.DeclaredAccessibility != Accessibility.Private)
                continue;
            if (matchedCandidateSymbols.Contains(methodSym.OriginalDefinition))
                continue;

            var declFull = RoslynSymbolHelper.NormalizeShadowedTypeFull(methodSym.ContainingType, shadowedFullName, strippedFullType);
            var bodyRoot = (SyntaxNode?)methodDecl.Body ?? methodDecl.ExpressionBody!;
            var usedParams = new HashSet<IParameterSymbol>(SymbolEqualityComparer.Default);
            foreach (var id in bodyRoot.DescendantNodes().OfType<IdentifierNameSyntax>())
            {
                if (model.GetSymbolInfo(id).Symbol is IParameterSymbol usedParam)
                    usedParams.Add(usedParam);
            }

            foreach (var param in methodSym.Parameters)
            {
                if (param.RefKind == RefKind.Out || param.Name == "_")
                    continue;
                if (usedParams.Contains(param))
                    continue;

                var unusedKey = $"obf-unused-param:{declFull}.{methodSym.Name}:{param.Name}";
                if (reportedMismatches.Add(unusedKey))
                {
                    mismatches.Add(
                        $"Unused parameter '{param.Name}' in reconstructed private helper '{methodSym.Name}' " +
                        "(likely a dropped conditional branch during control-flow unflattening).");
                }
            }
        }
    }
}
