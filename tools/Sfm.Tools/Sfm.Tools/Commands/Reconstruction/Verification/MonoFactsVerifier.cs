using System.Text.Json;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Operations;
using Sfm.Tools.Services.Roslyn;

namespace Sfm.Tools.Commands.Reconstruction.Verification;

internal static class MonoFactsVerifier
{
    public static (List<string> Mismatches, List<string> Warnings) Verify(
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
        CollectCandidateCalleesAndStrings(
            root, model, shadowedFullName, strippedFullType, referencedCallees, stringLiterals);

        // Build candidate type tree and auto-property / event lookup sets
        var ownTypeTree = new Dictionary<string, INamedTypeSymbol>(StringComparer.Ordinal);
        CollectTypeTree(targetSymbol, shadowedFullName, strippedFullType, ownTypeTree);

        var autoPropGetters = new HashSet<(string TypeFull, string Name)>();
        var autoPropSetters = new HashSet<(string TypeFull, string Name)>();
        var events = new HashSet<(string TypeFull, string Name)>();
        foreach (var (tFull, sym) in ownTypeTree)
        {
            foreach (var prop in sym.GetMembers().OfType<IPropertySymbol>())
            {
                var hasBacking = sym.GetMembers().OfType<IFieldSymbol>()
                    .Any(f => f.IsImplicitlyDeclared && SymbolEqualityComparer.Default.Equals(f.AssociatedSymbol, prop));
                if (hasBacking)
                {
                    if (prop.GetMethod is not null) autoPropGetters.Add((tFull, prop.Name));
                    if (prop.SetMethod is not null) autoPropSetters.Add((tFull, prop.Name));
                }
            }

            foreach (var ev in sym.GetMembers().OfType<IEventSymbol>())
                events.Add((tFull, ev.Name));
        }

        // Class-wide C# facts via CSharpFactExtractor
        var classWideCs = new CSharpFactsBag();
        CSharpFactExtractor.CollectFromNode(
            root, model, compilation, shadowedFullName, strippedFullType, classWideCs, null);

        // Per-method C# facts cache for own methods
        var perMethodCache = BuildPerMethodCsFacts(
            root, model, compilation, ownTypeTree, shadowedFullName, strippedFullType);

        var checkedCallees = new HashSet<string>(StringComparer.Ordinal);
        var checkedStrings = new HashSet<string>(StringComparer.Ordinal);
        var reportedMismatches = new HashSet<string>(StringComparer.Ordinal);
        var reportedWarnings = new HashSet<string>(StringComparer.Ordinal);
        var matchedCandidateKeys = new HashSet<(string DeclaringFullType, string MethodName, int ParamCount)>();
        var unmatchedObfuscatedFieldReads = new HashSet<(string DeclaringTypeFull, string LogicalName)>();
        var hasUnmatchedObfuscatedMethods = false;

        foreach (var method in facts.Methods)
        {
            // 1. Callees (class-wide, matching NativeFactsVerifier semantics)
            foreach (var callee in method.Callees)
            {
                if (callee.IsPrivateScopeOrObfuscatedHelper)
                    continue;

                if (NormalizeCilCallee(callee.TypeFull, callee.MethodName) is not { } normalized)
                    continue;

                if (!checkedCallees.Add(normalized.FullKey))
                    continue;

                if (!referencedCallees.Contains(normalized.FullKey) &&
                    !referencedCallees.Contains(normalized.ShortKey) &&
                    !IsInaccessibleExternalCall(compilation, targetSymbol, strippedFullType,
                        normalized.TypePart, normalized.MethodPart, assembly))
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
            var methodKey = (method.DeclaringFullType, method.MethodName, method.ParamCount);
            var canCheckPerMethod = !method.IsCompilerGeneratedOwner &&
                                    !method.IsCompilerGeneratedMethod &&
                                    perMethodCache.TryGetValue(methodKey, out var perMethodCs);
            if (canCheckPerMethod)
                matchedCandidateKeys.Add(methodKey);
            perMethodCs = canCheckPerMethod
                ? perMethodCache[methodKey]
                : null;

            var isUnmatchedObfuscatedMethod = !canCheckPerMethod &&
                                              !method.IsCompilerGeneratedOwner &&
                                              !method.IsCompilerGeneratedMethod &&
                                              !MonoCilFactExtractor.IsValidCSharpMethodName(method.MethodName);
            if (isUnmatchedObfuscatedMethod)
                hasUnmatchedObfuscatedMethods = true;

            foreach (var fa in method.FieldAccesses)
            {
                if (!ownTypeTree.ContainsKey(fa.DeclaringTypeFull))
                    continue;

                if (fa.IsWrite)
                {
                    var satisfiedByAutoAccessor =
                        (fa.IsBackingField && method.MethodName == $"set_{fa.LogicalName}" &&
                         autoPropSetters.Contains((fa.DeclaringTypeFull, fa.LogicalName))) ||
                        ((method.MethodName == $"add_{fa.LogicalName}" || method.MethodName == $"remove_{fa.LogicalName}") &&
                         events.Contains((fa.DeclaringTypeFull, fa.LogicalName)));

                    var isCtor = method.MethodName is ".ctor" or ".cctor";
                    var writtenInMethod = !canCheckPerMethod || isCtor
                        ? classWideCs.FieldWrites.Contains((fa.DeclaringTypeFull, fa.LogicalName))
                        : perMethodCs!.FieldWrites.Contains((fa.DeclaringTypeFull, fa.LogicalName)) ||
                          HasFieldWriteInCalledOwnMethods(perMethodCs, perMethodCache, shadowedFullName, strippedFullType,
                              fa.DeclaringTypeFull, fa.LogicalName);

                    if (!satisfiedByAutoAccessor && !writtenInMethod)
                    {
                        var key = canCheckPerMethod && !isCtor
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
                    MonoCilFactExtractor.IsValidCSharpIdentifier(fa.LogicalName))
                {
                    unmatchedObfuscatedFieldReads.Add((fa.DeclaringTypeFull, fa.LogicalName));
                }

                if (fa.IsRead && canCheckPerMethod)
                {
                    var satisfiedByAutoAccessor =
                        (fa.IsBackingField && method.MethodName == $"get_{fa.LogicalName}" &&
                         autoPropGetters.Contains((fa.DeclaringTypeFull, fa.LogicalName))) ||
                        ((method.MethodName == $"add_{fa.LogicalName}" || method.MethodName == $"remove_{fa.LogicalName}") &&
                         events.Contains((fa.DeclaringTypeFull, fa.LogicalName)));

                    if (!satisfiedByAutoAccessor &&
                        !perMethodCs!.FieldReads.Contains((fa.DeclaringTypeFull, fa.LogicalName)) &&
                        !classWideCs.FieldReads.Contains((fa.DeclaringTypeFull, fa.LogicalName)))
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
                if (SemanticFactVerifier.IsTrivialOrNoiseFloat(fc.Value))
                    continue;

                if (!SemanticFactVerifier.MatchesFloat(fc.Value, fc.NBytes, classWideCs, []))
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
                perMethodCache,
                matchedCandidateKeys,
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
        Dictionary<(string DeclaringFullType, string MethodName, int ParamCount), CSharpFactsBag> perMethodCache,
        HashSet<(string DeclaringFullType, string MethodName, int ParamCount)> matchedCandidateKeys,
        CSharpFactsBag classWideCs,
        HashSet<(string DeclaringTypeFull, string LogicalName)> unmatchedObfuscatedFieldReads,
        HashSet<string> reportedMismatches,
        List<string> mismatches)
    {
        var unmatchedCandidateReads = new HashSet<(string DeclaringTypeFull, string LogicalName)>();
        var hasUnmatchedCandidateMethods = false;
        foreach (var (key, bag) in perMethodCache)
        {
            if (matchedCandidateKeys.Contains(key))
                continue;
            if (key.MethodName is ".ctor" or ".cctor")
                continue;

            hasUnmatchedCandidateMethods = true;
            unmatchedCandidateReads.UnionWith(bag.FieldReads);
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

            var declFull = NormalizeCandidateType(methodSym.ContainingType, shadowedFullName, strippedFullType);
            var key = (declFull, methodSym.Name, methodSym.Parameters.Length);
            if (matchedCandidateKeys.Contains(key))
                continue;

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

    private static void CollectCandidateCalleesAndStrings(
        SyntaxNode root,
        SemanticModel model,
        string shadowedFullName,
        string strippedFullType,
        HashSet<string> referencedCallees,
        HashSet<string> stringLiterals)
    {
        void AddMethodKey(IMethodSymbol m)
        {
            void RecordOne(IMethodSymbol sym)
            {
                var tName = NormalizeCandidateType(sym.ContainingType, shadowedFullName, strippedFullType);
                var mName = sym.Name;
                if (string.IsNullOrEmpty(tName) || string.IsNullOrEmpty(mName))
                    return;

                referencedCallees.Add($"{tName}.{mName}");
                var shortType = tName.Contains('.') ? tName[(tName.LastIndexOf('.') + 1)..] : tName;
                referencedCallees.Add($"{shortType}.{mName}");
            }

            RecordOne(m);

            // CIL callvirt targets the declaring base virtual slot or interface slot, while Roslyn binds
            // to the most derived override on the static receiver type.
            for (var ov = m.OverriddenMethod; ov is not null; ov = ov.OverriddenMethod)
                RecordOne(ov);

            foreach (var ifaceImpl in m.ExplicitInterfaceImplementations)
                RecordOne(ifaceImpl);
        }

        void AddSymbol(ISymbol sym)
        {
            switch (sym)
            {
                case IMethodSymbol m:
                    AddMethodKey(m);
                    break;
                case IPropertySymbol p:
                    if (p.GetMethod is not null) AddMethodKey(p.GetMethod);
                    if (p.SetMethod is not null) AddMethodKey(p.SetMethod);
                    break;
                case IEventSymbol ev:
                    if (ev.AddMethod is not null) AddMethodKey(ev.AddMethod);
                    if (ev.RemoveMethod is not null) AddMethodKey(ev.RemoveMethod);
                    break;
            }
        }

        void AddSymbolInfo(SymbolInfo info)
        {
            if (info.Symbol is not null)
            {
                AddSymbol(info.Symbol);
                return;
            }

            foreach (var cand in info.CandidateSymbols)
                AddSymbol(cand);
        }

        foreach (var node in root.DescendantNodes())
        {
            switch (node)
            {
                case InvocationExpressionSyntax inv:
                    AddSymbolInfo(model.GetSymbolInfo(inv));
                    break;
                case ObjectCreationExpressionSyntax objCreate:
                    AddSymbolInfo(model.GetSymbolInfo(objCreate));
                    break;
                case ImplicitObjectCreationExpressionSyntax implicitCreate:
                    AddSymbolInfo(model.GetSymbolInfo(implicitCreate));
                    break;
                case ElementAccessExpressionSyntax elemAccess:
                    AddSymbolInfo(model.GetSymbolInfo(elemAccess));
                    break;
                case ElementBindingExpressionSyntax elemBinding:
                    AddSymbolInfo(model.GetSymbolInfo(elemBinding));
                    break;
                case ForEachStatementSyntax forEach:
                    var feInfo = model.GetForEachStatementInfo(forEach);
                    if (feInfo.GetEnumeratorMethod is not null) AddMethodKey(feInfo.GetEnumeratorMethod);
                    if (feInfo.MoveNextMethod is not null) AddMethodKey(feInfo.MoveNextMethod);
                    if (feInfo.CurrentProperty is { GetMethod: { } currentGetter, }) AddMethodKey(currentGetter);
                    if (feInfo.DisposeMethod is not null) AddMethodKey(feInfo.DisposeMethod);
                    break;
                case MemberAccessExpressionSyntax member:
                    AddSymbolInfo(model.GetSymbolInfo(member));
                    break;
                case IdentifierNameSyntax ident:
                    AddSymbolInfo(model.GetSymbolInfo(ident));
                    break;
                case LiteralExpressionSyntax lit when lit.IsKind(SyntaxKind.StringLiteralExpression):
                    if (lit.Token.Value is string { Length: > 0, } s)
                        stringLiterals.Add(s);
                    break;
                case InterpolatedStringExpressionSyntax interpExpr:
                {
                    var fmt = BuildCompositeFormatString(interpExpr);
                    if (!string.IsNullOrEmpty(fmt))
                        stringLiterals.Add(fmt);
                    break;
                }
                case InterpolatedStringTextSyntax interpText:
                    if (!string.IsNullOrEmpty(interpText.TextToken.ValueText))
                        stringLiterals.Add(interpText.TextToken.ValueText);
                    break;
                case ExpressionSyntax expr:
                    var constVal = model.GetConstantValue(expr);
                    if (constVal.HasValue && constVal.Value is string { Length: > 0, } cs)
                        stringLiterals.Add(cs);
                    break;
            }
        }
    }

    private static string BuildCompositeFormatString(InterpolatedStringExpressionSyntax interp)
    {
        var sb = new System.Text.StringBuilder();
        var argIndex = 0;
        foreach (var content in interp.Contents)
        {
            switch (content)
            {
                case InterpolatedStringTextSyntax text:
                    sb.Append(text.TextToken.ValueText);
                    break;
                case InterpolationSyntax hole:
                    sb.Append('{').Append(argIndex++);
                    if (hole.AlignmentClause is { Value: { } alignExpr, })
                        sb.Append(',').Append(alignExpr.ToString().Trim());
                    if (hole.FormatClause is { FormatStringToken: { ValueText: { Length: > 0, } fmt, }, })
                        sb.Append(':').Append(fmt);
                    sb.Append('}');
                    break;
            }
        }

        return sb.ToString();
    }

    private static Dictionary<(string DeclaringFullType, string MethodName, int ParamCount), CSharpFactsBag>
        BuildPerMethodCsFacts(
            SyntaxNode root,
            SemanticModel model,
            CSharpCompilation compilation,
            Dictionary<string, INamedTypeSymbol> ownTypeTree,
            string shadowedFullName,
            string strippedFullType)
    {
        var map = new Dictionary<(string, string, int), CSharpFactsBag>();
        var ownSymbols = new HashSet<INamedTypeSymbol>(ownTypeTree.Values, SymbolEqualityComparer.Default);

        void Record(IMethodSymbol methodSym, SyntaxNode bodyNode)
        {
            if (!ownSymbols.Contains(methodSym.ContainingType))
                return;

            var declFull = NormalizeCandidateType(methodSym.ContainingType, shadowedFullName, strippedFullType);
            var key = (declFull, methodSym.Name, methodSym.Parameters.Length);
            if (!map.TryGetValue(key, out var bag))
            {
                bag = new CSharpFactsBag();
                map[key] = bag;
            }

            CSharpFactExtractor.CollectFromNode(bodyNode, model, compilation, shadowedFullName, strippedFullType, bag, null);
        }

        foreach (var node in root.DescendantNodes())
        {
            switch (node)
            {
                case BaseMethodDeclarationSyntax m when model.GetDeclaredSymbol(m) is { } sym:
                    Record(sym, m);
                    break;
                case AccessorDeclarationSyntax acc when model.GetDeclaredSymbol(acc) is { } sym:
                    Record(sym, acc);
                    break;
                case PropertyDeclarationSyntax { ExpressionBody: not null, } prop
                    when model.GetDeclaredSymbol(prop) is { GetMethod: { } getter, }:
                    Record(getter, prop.ExpressionBody);
                    break;
                case IndexerDeclarationSyntax { ExpressionBody: not null, } idx
                    when model.GetDeclaredSymbol(idx) is { GetMethod: { } getter, }:
                    Record(getter, idx.ExpressionBody);
                    break;
            }
        }

        return map;
    }

    private static (string FullKey, string ShortKey, string TypePart, string MethodPart)?
        NormalizeCilCallee(string typePart, string methodPart)
    {
        if (string.IsNullOrEmpty(typePart) ||
            string.IsNullOrEmpty(methodPart) ||
            typePart.StartsWith('<') ||
            typePart.Contains(".<", StringComparison.Ordinal) ||
            methodPart.StartsWith('<') ||
            typePart.EndsWith('.') ||
            methodPart is ".ctor" or ".cctor" ||
            methodPart.StartsWith("op_", StringComparison.Ordinal) ||
            methodPart.StartsWith("Internal_", StringComparison.Ordinal) ||
            typePart.StartsWith("System.", StringComparison.Ordinal) ||
            typePart.StartsWith("Mono.", StringComparison.Ordinal) ||
            typePart.StartsWith("UnityEngine.Bindings.", StringComparison.Ordinal) ||
            typePart.StartsWith("UnityEngine.Scripting.", StringComparison.Ordinal) ||
            typePart.StartsWith("__", StringComparison.Ordinal))
        {
            return null;
        }

        if (typePart.StartsWith("UnityEngine.", StringComparison.Ordinal))
        {
            if (methodPart.EndsWith("_Injected", StringComparison.Ordinal))
                return null;
            if ((methodPart.StartsWith("get_", StringComparison.Ordinal) ||
                 methodPart.StartsWith("set_", StringComparison.Ordinal)) &&
                methodPart is "get_transform" or "get_gameObject" or "get_enabled" or "get_Instance")
            {
                return null;
            }
        }

        var shortType = typePart.Contains('.') ? typePart[(typePart.LastIndexOf('.') + 1)..] : typePart;
        if (!MonoCilFactExtractor.IsValidCSharpIdentifier(shortType) ||
            !MonoCilFactExtractor.IsValidCSharpMethodName(methodPart))
        {
            return null;
        }

        return ($"{typePart}.{methodPart}", $"{shortType}.{methodPart}", typePart, methodPart);
    }

    private static bool IsInaccessibleExternalCall(
        CSharpCompilation compilation,
        INamedTypeSymbol targetSymbol,
        string targetFullType,
        string typePart,
        string methodPart,
        string assembly)
    {
        if (string.Equals(typePart, targetFullType, StringComparison.Ordinal) ||
            typePart.StartsWith(targetFullType + ".", StringComparison.Ordinal))
        {
            return false;
        }

        var resolved = ResolveTypeSymbols(compilation, typePart);
        var external = resolved
            .Where(s => !string.Equals(s.ContainingAssembly?.Name, assembly, StringComparison.OrdinalIgnoreCase) &&
                        !string.Equals(s.ContainingAssembly?.Name, CandidateCompiler.CandidateAssemblyName, StringComparison.OrdinalIgnoreCase))
            .ToList();
        if (external.Count > 0 && external.Count == resolved.Count)
        {
            return !external.Any(ext =>
                IsPubliclyAccessibleType(ext) && HasAccessibleMethod(ext, targetSymbol, methodPart));
        }

        return false;
    }

    private static List<INamedTypeSymbol> ResolveTypeSymbols(CSharpCompilation compilation, string typePart)
    {
        if (string.IsNullOrEmpty(typePart))
            return [];

        var current = new List<INamespaceOrTypeSymbol> { compilation.GlobalNamespace, };
        foreach (var segment in typePart.Split('.'))
        {
            if (segment.Length == 0)
                return [];
            var next = new List<INamespaceOrTypeSymbol>();
            foreach (var container in current)
            {
                foreach (var member in container.GetMembers(segment))
                {
                    if (member is INamespaceSymbol or INamedTypeSymbol)
                        next.Add((INamespaceOrTypeSymbol)member);
                }
            }

            if (next.Count == 0)
                return [];
            current = next;
        }

        return current.OfType<INamedTypeSymbol>().ToList();
    }

    private static bool IsPubliclyAccessibleType(INamedTypeSymbol type)
    {
        for (var current = type; current is not null; current = current.ContainingType)
        {
            if (current.DeclaredAccessibility != Accessibility.Public)
                return false;
        }

        return true;
    }

    private static bool HasAccessibleMethod(INamedTypeSymbol extSymbol, INamedTypeSymbol targetSymbol, string methodPart)
    {
        var canAccessProtected = DerivesFrom(targetSymbol, extSymbol);
        for (var current = extSymbol; current is not null; current = current.BaseType)
        {
            foreach (var m in current.GetMembers(methodPart).OfType<IMethodSymbol>())
            {
                if (m.DeclaredAccessibility == Accessibility.Public ||
                    (canAccessProtected && m.DeclaredAccessibility is Accessibility.Protected
                        or Accessibility.ProtectedOrInternal))
                {
                    return true;
                }
            }
        }

        return false;
    }

    private static bool DerivesFrom(INamedTypeSymbol? derived, INamedTypeSymbol baseType)
    {
        for (var current = derived; current is not null; current = current.BaseType)
        {
            if (SymbolEqualityComparer.Default.Equals(current.OriginalDefinition, baseType.OriginalDefinition))
                return true;
        }

        return false;
    }

    private static string NormalizeCandidateType(INamedTypeSymbol type, string shadowedFullName, string strippedFullType)
    {
        var full = RoslynReferenceLoader.FormatDotFullName(type);
        if (string.Equals(full, shadowedFullName, StringComparison.Ordinal))
            return strippedFullType;
        if (full.StartsWith(shadowedFullName + ".", StringComparison.Ordinal))
            return strippedFullType + full[shadowedFullName.Length..];
        return full;
    }

    private static bool HasFieldWriteInCalledOwnMethods(
        CSharpFactsBag methodBag,
        Dictionary<(string DeclaringFullType, string MethodName, int ParamCount), CSharpFactsBag> perMethodCache,
        string shadowedFullName,
        string strippedFullType,
        string declaringTypeFull,
        string logicalName)
    {
        foreach (var called in methodBag.CalledOwnMethods)
        {
            var decl = NormalizeCandidateType(called.ContainingType, shadowedFullName, strippedFullType);
            if (perMethodCache.TryGetValue((decl, called.Name, called.Parameters.Length), out var calleeBag) &&
                calleeBag.FieldWrites.Contains((declaringTypeFull, logicalName)))
            {
                return true;
            }
        }

        return false;
    }

    private static void CollectTypeTree(
        INamedTypeSymbol root,
        string shadowedFullName,
        string strippedTarget,
        Dictionary<string, INamedTypeSymbol> map)
    {
        var full = NormalizeCandidateType(root, shadowedFullName, strippedTarget);
        map[full] = root;
        foreach (var nested in root.GetTypeMembers())
            CollectTypeTree(nested, shadowedFullName, strippedTarget, map);
    }
}
