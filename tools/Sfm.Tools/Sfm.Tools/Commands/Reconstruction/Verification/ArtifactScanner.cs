using System.Text.RegularExpressions;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Sfm.Tools.Commands.Reconstruction.Verification;

internal static class ArtifactScanner
{
    private static readonly (string Name, Regex Pattern)[] LineRules =
    [
        ("Cpp2ILInjected", new Regex(@"\b(?:Cpp2ILInjected|Cpp2ILHelpers)\w*", RegexOptions.Compiled)),
        ("NoteDecompilerIssue", new Regex(@"\bNoteDecompilerIssue\w*", RegexOptions.Compiled)),
        ("ILSpyError",
            new Regex("Error decompiling|ILSpy could not decompile|Abort transformation to avoid stack overflow",
                RegexOptions.Compiled)),
        ("ILLabel",
            new Regex(@"\bgoto\s+IL_[0-9A-Fa-f]+|//\s*IL_[0-9A-Fa-f]+:|\bIL_[0-9A-Fa-f]{4,}\s*:",
                RegexOptions.Compiled)),
        ("FindEntry", new Regex(@"\.FindEntry\s*\(", RegexOptions.Compiled)),
        ("MangledCompilerName", new Regex(@"_003[CE]|_002[1E]|_007C|\bCS_0024", RegexOptions.Compiled)),
        ("DeadNullThrow", new Regex(@"throw\s+new\s+NullReferenceException\s*\(", RegexOptions.Compiled)),
        ("MissingMethodThrow", new Regex(@"\bnew\s+MissingMethodException\s*\(", RegexOptions.Compiled)),
        ("NullReceiverCall", new Regex(@"\(\([^)\n]+\)null\)\.", RegexOptions.Compiled)),
        ("UnmanagedMemoryLoad",
            new Regex(@"Unmanaged memory (?:load|store)", RegexOptions.Compiled)),
        ("UnsafeArtifact", new Regex(@"\bUnsafe\.As\s*<", RegexOptions.Compiled)),
        ("SimdZeroArtifact", new Regex(@"(?<![0-9.])0f\s*\*|\*\s*0f(?![0-9A-Za-z_])", RegexOptions.Compiled)),
        ("BackingFieldArtifact", new Regex(@"__BackingField\b", RegexOptions.Compiled)),
        ("PropertyAccessorArtifact", new Regex(@"\.(?:get|set)_Item\s*\(", RegexOptions.Compiled)),
        ("RawIdaPseudocode",
            new Regex(@"\b(?:__int64|_QWORD|_DWORD|sub_[0-9A-Fa-f]{6,})\b|->fields\.", RegexOptions.Compiled)),
        ("UnresolvedMarker",
            new Regex(@"\b(?:TODO|FIXME)\b|//\s*Unresolved\s*:", RegexOptions.IgnoreCase | RegexOptions.Compiled)),
    ];

    private static readonly Regex TriviaDirectEvasionRegex = new(
        @"Cpp2IL(?:Helpers|Injected)|NoteDecompilerIssue|DisabledLoad\s*:",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex TriviaDisabledSuffixRegex = new(
        @"\w+_Disabled\b",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex TriviaDecompilerOrUnsafeMarkerRegex = new(
        @"\b(?:Cpp2IL\w*|NoteDecompilerIssue\w*|Decompil\w*|ILSpy|Unsafe\w*|Unmanaged\w*|IL_[0-9A-Fa-f]{4,})\b|DisabledLoad\s*:",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    public static (List<ArtifactIssue> Issues, HashSet<string> UnresolvedGenericExceptionMethods) Scan(
        string sourceText,
        SyntaxTree syntaxTree,
        CSharpCompilation compilation,
        Dictionary<string, long> methodSizes,
        HashSet<string> pureNoopMethods,
        IReadOnlyList<NativeMethodFacts>? nativeMethods = null,
        IReadOnlyList<ExtraMethodFacts>? extraTargetMethods = null,
        string? targetFullType = null)
    {
        var observedExceptions = new HashSet<string>(StringComparer.Ordinal);
        void CollectExceptions(IEnumerable<string> callees)
        {
            foreach (var callee in callees)
            {
                var sep = callee.IndexOf("$$", StringComparison.Ordinal);
                if (sep <= 0)
                    continue;
                var typeSegment = callee[..sep];
                var dot = typeSegment.LastIndexOf('.');
                var simpleName = dot >= 0 ? typeSegment[(dot + 1)..] : typeSegment;
                if (simpleName.EndsWith("Exception", StringComparison.Ordinal))
                    observedExceptions.Add(simpleName);
            }
        }

        if (nativeMethods is not null)
        {
            foreach (var method in nativeMethods)
                CollectExceptions(method.Callees);
        }

        if (extraTargetMethods is not null)
        {
            foreach (var method in extraTargetMethods)
                CollectExceptions(method.Callees);
        }

        var issues = new List<ArtifactIssue>();
        var unresolvedGenericExceptionMethods = new HashSet<string>(StringComparer.Ordinal);
        var root = syntaxTree.GetRoot();
        var model = compilation.GetSemanticModel(syntaxTree);

        var lines = sourceText.Split('\n');
        for (var i = 0; i < lines.Length; i++)
        {
            var line = lines[i];
            foreach (var (name, regex) in LineRules)
            {
                if (!regex.IsMatch(line))
                    continue;
                if (name == "DeadNullThrow" && observedExceptions.Contains("NullReferenceException"))
                    continue;

                if (name == "DeadNullThrow")
                    RecordEnclosingGenericMethod(root, syntaxTree.GetText().Lines[i].Start, unresolvedGenericExceptionMethods);

                issues.Add(new ArtifactIssue(i + 1, name, line.Trim()));
            }
        }

        // AST check for NotImplementedException / NotSupportedException creation (ignores comments and using aliases)
        foreach (var creation in root.DescendantNodes().OfType<BaseObjectCreationExpressionSyntax>())
        {
            var typeName = model.GetTypeInfo(creation).Type?.Name;
            if (typeName is null && creation is ObjectCreationExpressionSyntax explicitCreate)
                typeName = ExtractSimpleTypeName(explicitCreate.Type);

            if (typeName is not ("NotImplementedException" or "NotSupportedException"))
                continue;
            if (observedExceptions.Contains(typeName))
                continue;

            var lineNum = creation.GetLocation().GetLineSpan().StartLinePosition.Line + 1;
            issues.Add(new ArtifactIssue(lineNum, "StubException", creation.ToString()));
            if (FindEnclosingGenericMethodName(creation) is { } genericMethod)
                unresolvedGenericExceptionMethods.Add(genericMethod);
        }

        foreach (var token in root.DescendantTokens())
        {
            if (token.IsKind(SyntaxKind.UnsafeKeyword))
            {
                var lineNum = token.GetLocation().GetLineSpan().StartLinePosition.Line + 1;
                issues.Add(new ArtifactIssue(lineNum, "UnsafeCode",
                    "Game classes must not use 'unsafe' blocks or modifiers; reconstruct proper managed types/variables."));
            }
        }

        // AST check for unbacked 'extern' declarations (without [DllImport] or [MethodImpl(InternalCall)])
        foreach (var decl in root.DescendantNodes().OfType<BaseMethodDeclarationSyntax>())
        {
            if (!decl.Modifiers.Any(SyntaxKind.ExternKeyword))
                continue;

            var symbol = model.GetDeclaredSymbol(decl);
            if (HasBackedExternAttribute(symbol))
                continue;

            var lineNum = decl.GetLocation().GetLineSpan().StartLinePosition.Line + 1;
            var declName = symbol?.Name ?? decl.Kind().ToString();
            issues.Add(new ArtifactIssue(
                lineNum,
                "UnbackedExternMethod",
                $"Extern method '{declName}' must have [DllImport] or [MethodImpl(MethodImplOptions.InternalCall)]; reconstruct its managed body instead."));
        }

        // AST check for empty/trivial stub bodies on large native methods, and hallucinated bodies on pure 'ret' no-ops.
        // methodSizes and pureNoopMethods are loaded for the outer target type only; skip nested-type methods to avoid
        // name/arity collisions (e.g. Reset/0, Dispose/0).
        var targetTypeSymbol = targetFullType is not null
            ? compilation.Assembly.GetTypeByMetadataName(TypeNameHelper.ToMetadataName(targetFullType))
            : null;
        foreach (var method in root.DescendantNodes().OfType<MethodDeclarationSyntax>())
        {
            if (targetTypeSymbol is not null &&
                model.GetDeclaredSymbol(method) is { ContainingType: { } ct } &&
                !SymbolEqualityComparer.Default.Equals(ct.OriginalDefinition, targetTypeSymbol.OriginalDefinition))
            {
                continue;
            }

            var mName = method.Identifier.Text;
            var paramCount = method.ParameterList.Parameters.Count;
            var key = $"{mName}/{paramCount}";

            if (pureNoopMethods.Contains(key) && !IsPureEmptyVoidBody(method))
            {
                var lineNum = method.GetLocation().GetLineSpan().StartLinePosition.Line + 1;
                issues.Add(new ArtifactIssue(
                    lineNum,
                    "NonEmptyNativeNoop",
                    $"Method '{mName}' is an empty 'ret' no-op in GameAssembly.dll; keep its body empty instead of inventing calls."));
                continue;
            }

            if (!methodSizes.TryGetValue(key, out var nativeSize) || nativeSize <= 48)
                continue;

            if (IsTrivialStubBody(method, model, observedExceptions))
            {
                var lineNum = method.GetLocation().GetLineSpan().StartLinePosition.Line + 1;
                issues.Add(new ArtifactIssue(lineNum, "TrivialStubBody",
                    $"Method '{mName}' has native size {nativeSize} bytes but an empty or trivial constant-return body."));
            }
        }

        ScanPreprocessorAndTriviaEvasion(root, issues);
        ScanSemanticPitfalls(root, model, issues);

        return (issues, unresolvedGenericExceptionMethods);
    }

    private static void ScanPreprocessorAndTriviaEvasion(SyntaxNode root, List<ArtifactIssue> issues)
    {
        foreach (var trivia in root.DescendantTrivia())
        {
            if (trivia.GetStructure() is ConditionalDirectiveTriviaSyntax conditional &&
                IsConstantFalseDirectiveCondition(conditional.Condition))
            {
                var lineNum = trivia.GetLocation().GetLineSpan().StartLinePosition.Line + 1;
                issues.Add(new ArtifactIssue(
                    lineNum,
                    "DisabledPreprocessorBlock",
                    $"Constant-false preprocessor directive '{conditional.ToString().Trim()}' is forbidden in reconstructed source."));
                continue;
            }

            if (trivia.Kind() is not (SyntaxKind.DisabledTextTrivia
                or SyntaxKind.SingleLineCommentTrivia
                or SyntaxKind.MultiLineCommentTrivia
                or SyntaxKind.SingleLineDocumentationCommentTrivia
                or SyntaxKind.MultiLineDocumentationCommentTrivia))
            {
                continue;
            }

            var text = trivia.ToFullString();
            var triviaHasDecompilerMarker = TriviaDecompilerOrUnsafeMarkerRegex.IsMatch(text);
            var startLine = trivia.GetLocation().GetLineSpan().StartLinePosition.Line + 1;
            var triviaLines = text.Split('\n');
            for (var i = 0; i < triviaLines.Length; i++)
            {
                var trimmed = triviaLines[i].Trim();
                if (trimmed.Length == 0)
                    continue;

                var isDirectEvasion = TriviaDirectEvasionRegex.IsMatch(trimmed);
                var isDisabledEvasion = triviaHasDecompilerMarker && TriviaDisabledSuffixRegex.IsMatch(trimmed);
                if (!isDirectEvasion && !isDisabledEvasion)
                    continue;

                issues.Add(new ArtifactIssue(startLine + i, "DecompilerEvasionTrivia", trimmed));
            }
        }
    }

    private static bool IsConstantFalseDirectiveCondition(ExpressionSyntax condition)
    {
        while (condition is ParenthesizedExpressionSyntax paren)
            condition = paren.Expression;

        return condition switch
        {
            LiteralExpressionSyntax lit =>
                lit.IsKind(SyntaxKind.FalseLiteralExpression) ||
                string.Equals(lit.Token.ValueText, "0", StringComparison.Ordinal),
            IdentifierNameSyntax id =>
                string.Equals(id.Identifier.ValueText, "FALSE", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(id.Identifier.ValueText, "0", StringComparison.Ordinal),
            PrefixUnaryExpressionSyntax { RawKind: (int)SyntaxKind.LogicalNotExpression, Operand: var operand } =>
                IsConstantTrueDirectiveCondition(operand),
            BinaryExpressionSyntax { RawKind: (int)SyntaxKind.LogicalAndExpression, Left: var left, Right: var right } =>
                IsConstantFalseDirectiveCondition(left) || IsConstantFalseDirectiveCondition(right),
            BinaryExpressionSyntax { RawKind: (int)SyntaxKind.LogicalOrExpression, Left: var left, Right: var right } =>
                IsConstantFalseDirectiveCondition(left) && IsConstantFalseDirectiveCondition(right),
            _ => false,
        };
    }

    private static bool IsConstantTrueDirectiveCondition(ExpressionSyntax condition)
    {
        while (condition is ParenthesizedExpressionSyntax paren)
            condition = paren.Expression;

        return condition switch
        {
            LiteralExpressionSyntax lit =>
                lit.IsKind(SyntaxKind.TrueLiteralExpression) ||
                string.Equals(lit.Token.ValueText, "1", StringComparison.Ordinal),
            IdentifierNameSyntax id =>
                string.Equals(id.Identifier.ValueText, "TRUE", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(id.Identifier.ValueText, "1", StringComparison.Ordinal),
            _ => false,
        };
    }

    private static void ScanSemanticPitfalls(SyntaxNode root, SemanticModel model, List<ArtifactIssue> issues)
    {
        // 1. Classic Cpp2IL 12-byte Vector3 copy artifact: `<vec> = <Vector3 expr>; <vec>.z = 0f;`
        //    (without writing .x/.y, where RHS is a non-default/non-constructor Vector3 expression).
        foreach (var block in root.DescendantNodes().OfType<BlockSyntax>())
        {
            var stmts = block.Statements;
            for (var i = 0; i + 1 < stmts.Count; i++)
            {
                if (!TryGetSimpleZeroZWrite(stmts[i + 1], model, out var zeroZTarget))
                    continue;

                if (!TryGetPreviousVector3AssignTarget(stmts[i], model, out var prevTarget, out var prevRhs))
                    continue;

                if (!string.Equals(NormalizeExpr(zeroZTarget), NormalizeExpr(prevTarget), StringComparison.Ordinal))
                    continue;

                if (prevRhs is DefaultExpressionSyntax or LiteralExpressionSyntax or ObjectCreationExpressionSyntax or ImplicitObjectCreationExpressionSyntax)
                    continue;

                var lineNum = stmts[i + 1].GetLocation().GetLineSpan().StartLinePosition.Line + 1;
                issues.Add(new ArtifactIssue(
                    lineNum,
                    "SpuriousVector3ZeroZ",
                    $"'{stmts[i + 1].ToString().Trim()}' immediately zeroes '.z' after Vector3 assignment '{stmts[i].ToString().Trim()}' (classic Cpp2IL 12-byte Vector3 artifact; verify native actually writes 0f to .z)."));
            }

            // 2. Unity Rect.xMin/yMin mutation before width/height read/write in same block corrupts width/height.
            CheckRectMinMutation(block, model, issues);
        }

        // 3. Thin forwarding overload dropping a parameter while target overload accepts more parameters (optional args).
        foreach (var method in root.DescendantNodes().OfType<MethodDeclarationSyntax>())
            CheckUnusedForwardingParameter(method, model, issues);

        // 4. Activator.CreateInstance(Type, bool, bool) silently binds to Activator.CreateInstance(Type, params object[])
        //    when an LLM copies mscorlib's internal (Type, bool nonPublic, bool wrapExceptions) overload from native IL2CPP.
        foreach (var inv in root.DescendantNodes().OfType<InvocationExpressionSyntax>())
        {
            if (inv.ArgumentList.Arguments.Count == 3 &&
                model.GetSymbolInfo(inv).Symbol is IMethodSymbol
                {
                    Name: "CreateInstance",
                    ContainingType: { Name: "Activator", ContainingNamespace: { Name: "System", ContainingNamespace.IsGlobalNamespace: true } },
                    Parameters: [_, { IsParams: true }]
                } &&
                model.GetTypeInfo(inv.ArgumentList.Arguments[1].Expression).Type?.SpecialType == SpecialType.System_Boolean &&
                model.GetTypeInfo(inv.ArgumentList.Arguments[2].Expression).Type?.SpecialType == SpecialType.System_Boolean)
            {
                var lineNum = inv.GetLocation().GetLineSpan().StartLinePosition.Line + 1;
                issues.Add(new ArtifactIssue(
                    lineNum,
                    "ActivatorCreateInstanceBoolBool",
                    $"'{inv.ToString().Trim()}' binds to Activator.CreateInstance(Type, params object[]) instead of internal (Type, bool nonPublic, bool wrapExceptions); call Activator.CreateInstance(type, nonPublic)."));
            }
        }
    }

    private static bool TryGetSimpleZeroZWrite(StatementSyntax stmt, SemanticModel model, out ExpressionSyntax target)
    {
        target = null!;
        if (stmt is not ExpressionStatementSyntax
            {
                Expression: AssignmentExpressionSyntax
                {
                    RawKind: (int)SyntaxKind.SimpleAssignmentExpression,
                    Left: MemberAccessExpressionSyntax { Name.Identifier.ValueText: "z", Expression: var vecExpr, },
                    Right: var rhs,
                },
            })
        {
            return false;
        }

        if (!IsZeroFloatLiteral(rhs))
            return false;

        var vecType = model.GetTypeInfo(vecExpr).Type;
        if (vecType is null || !string.Equals(vecType.ToDisplayString(), "UnityEngine.Vector3", StringComparison.Ordinal))
            return false;

        target = vecExpr;
        return true;
    }

    private static bool TryGetPreviousVector3AssignTarget(
        StatementSyntax stmt,
        SemanticModel model,
        out ExpressionSyntax target,
        out ExpressionSyntax rhs)
    {
        target = null!;
        rhs = null!;

        if (stmt is ExpressionStatementSyntax
            {
                Expression: AssignmentExpressionSyntax
                {
                    RawKind: (int)SyntaxKind.SimpleAssignmentExpression,
                    Left: var lhs,
                    Right: var right,
                },
            })
        {
            var lhsType = model.GetTypeInfo(lhs).Type;
            if (lhsType is not null && string.Equals(lhsType.ToDisplayString(), "UnityEngine.Vector3", StringComparison.Ordinal))
            {
                target = lhs;
                rhs = right;
                return true;
            }
        }
        else if (stmt is LocalDeclarationStatementSyntax { Declaration.Variables: [{ Initializer.Value: var initExpr, } varDecl,], })
        {
            var localSym = model.GetDeclaredSymbol(varDecl) as ILocalSymbol;
            if (localSym is not null && string.Equals(localSym.Type.ToDisplayString(), "UnityEngine.Vector3", StringComparison.Ordinal))
            {
                target = SyntaxFactory.IdentifierName(varDecl.Identifier.ValueText);
                rhs = initExpr;
                return true;
            }
        }

        return false;
    }

    private static bool IsZeroFloatLiteral(ExpressionSyntax expr) => expr switch
    {
        LiteralExpressionSyntax { Token.Value: float f, } => f == 0f,
        LiteralExpressionSyntax { Token.Value: double d, } => d == 0.0,
        LiteralExpressionSyntax { Token.Value: int iv, } => iv == 0,
        _ => false,
    };

    private static string NormalizeExpr(ExpressionSyntax expr) =>
        string.Concat(expr.ToString().Where(c => !char.IsWhiteSpace(c)));

    private static void CheckRectMinMutation(BlockSyntax block, SemanticModel model, List<ArtifactIssue> issues)
    {
        var mutatedMinRects = new Dictionary<ISymbol, AssignmentExpressionSyntax>(SymbolEqualityComparer.Default);
        foreach (var stmt in block.Statements)
        {
            // Skip control-flow statements whose child blocks are checked independently so mutually exclusive
            // branches (e.g. if (a) r.xMin = 0; else r.width = 1;) do not trigger false positives.
            if (stmt is IfStatementSyntax or SwitchStatementSyntax or TryStatementSyntax
                or WhileStatementSyntax or ForStatementSyntax or ForEachStatementSyntax or DoStatementSyntax)
            {
                continue;
            }

            foreach (var assign in stmt.DescendantNodesAndSelf().OfType<AssignmentExpressionSyntax>())
            {
                if (assign.Left is not MemberAccessExpressionSyntax ma)
                    continue;

                var propName = ma.Name.Identifier.ValueText;
                var rectType = model.GetTypeInfo(ma.Expression).Type;
                if (rectType is null || !string.Equals(rectType.ToDisplayString(), "UnityEngine.Rect", StringComparison.Ordinal))
                    continue;

                var rectSym = model.GetSymbolInfo(ma.Expression).Symbol;
                if (rectSym is null)
                    continue;

                if (propName is "xMin" or "yMin")
                {
                    mutatedMinRects.TryAdd(rectSym, assign);
                }
                else if (propName is "width" or "height" &&
                         mutatedMinRects.TryGetValue(rectSym, out var priorMinAssign))
                {
                    var lineNum = priorMinAssign.GetLocation().GetLineSpan().StartLinePosition.Line + 1;
                    issues.Add(new ArtifactIssue(
                        lineNum,
                        "RectMinMutation",
                        $"Mutating '{priorMinAssign.Left}' before '{assign}' corrupts Rect width/height (Rect.xMin/yMin setters adjust width/height; use Rect.x/y instead)."));
                    mutatedMinRects.Remove(rectSym);
                }
            }
        }
    }

    private static void CheckUnusedForwardingParameter(MethodDeclarationSyntax method, SemanticModel model, List<ArtifactIssue> issues)
    {
        if (method.ParameterList.Parameters.Count == 0)
            return;

        InvocationExpressionSyntax? singleCall = null;
        if (method.ExpressionBody is { Expression: InvocationExpressionSyntax exprInv, })
        {
            singleCall = exprInv;
        }
        else if (method.Body is { Statements: [var onlyStmt,], })
        {
            singleCall = onlyStmt switch
            {
                ReturnStatementSyntax { Expression: InvocationExpressionSyntax retInv, } => retInv,
                ExpressionStatementSyntax { Expression: InvocationExpressionSyntax stmtInv, } => stmtInv,
                _ => null,
            };
        }

        if (singleCall is null)
            return;

        if (model.GetSymbolInfo(singleCall).Symbol is not IMethodSymbol targetMethod)
            return;

        if (!string.Equals(targetMethod.Name, method.Identifier.ValueText, StringComparison.Ordinal))
            return;

        if (targetMethod.Parameters.Length <= singleCall.ArgumentList.Arguments.Count)
            return;

        var usedIdentifiers = singleCall.ArgumentList.DescendantNodes()
            .OfType<IdentifierNameSyntax>()
            .Select(id => id.Identifier.ValueText)
            .ToHashSet(StringComparer.Ordinal);

        foreach (var param in method.ParameterList.Parameters)
        {
            var pname = param.Identifier.ValueText;
            if (usedIdentifiers.Contains(pname))
                continue;

            var paramSym = model.GetDeclaredSymbol(param);
            if (paramSym is null)
                continue;

            var matchesOmittedOptional = targetMethod.Parameters
                .Skip(singleCall.ArgumentList.Arguments.Count)
                .Any(tp => tp.IsOptional && SymbolEqualityComparer.Default.Equals(tp.Type, paramSym.Type));

            if (!matchesOmittedOptional)
                continue;

            var lineNum = singleCall.GetLocation().GetLineSpan().StartLinePosition.Line + 1;
            issues.Add(new ArtifactIssue(
                lineNum,
                "UnusedForwardingParameter",
                $"Forwarding overload '{method.Identifier.ValueText}' drops parameter '{pname}' instead of forwarding it to '{targetMethod.Name}'."));
        }
    }

    private static string? ExtractSimpleTypeName(TypeSyntax type) => type switch
    {
        IdentifierNameSyntax id => id.Identifier.ValueText,
        QualifiedNameSyntax q => q.Right.Identifier.ValueText,
        AliasQualifiedNameSyntax a => a.Name.Identifier.ValueText,
        _ => null,
    };

    private static string? FindEnclosingGenericMethodName(SyntaxNode node)
    {
        for (var current = node.Parent; current is not null; current = current.Parent)
        {
            if (current is MethodDeclarationSyntax { TypeParameterList.Parameters.Count: > 0, } method)
                return method.Identifier.ValueText;
        }

        return null;
    }

    private static void RecordEnclosingGenericMethod(SyntaxNode root, int position, HashSet<string> target)
    {
        var token = root.FindToken(position);
        if (token.Parent is not null && FindEnclosingGenericMethodName(token.Parent) is { } methodName)
            target.Add(methodName);
    }

    private static bool IsPureEmptyVoidBody(MethodDeclarationSyntax method)
    {
        if (method.ExpressionBody is not null)
            return false;

        if (method.Body is null)
            return true;

        var stmts = method.Body.Statements;
        return stmts is [] or [ReturnStatementSyntax { Expression: null, },];
    }

    private static bool HasBackedExternAttribute(IMethodSymbol? symbol)
    {
        if (symbol is null)
            return false;

        foreach (var attr in symbol.GetAttributes())
        {
            var fullName = attr.AttributeClass?.ToDisplayString();
            if (string.Equals(fullName, "System.Runtime.InteropServices.DllImportAttribute", StringComparison.Ordinal))
                return true;

            if (string.Equals(fullName, "System.Runtime.CompilerServices.MethodImplAttribute", StringComparison.Ordinal)
                && attr.ConstructorArguments.Length > 0
                && attr.ConstructorArguments[0].Value is int options
                && (options & 4096) != 0) // MethodImplOptions.InternalCall == 0x1000
            {
                return true;
            }
        }

        return false;
    }

    private static bool IsTrivialStubBody(
        MethodDeclarationSyntax method,
        SemanticModel model,
        HashSet<string> observedExceptions)
    {
        if (method.ExpressionBody is { Expression: var expr, })
            return IsTrivialExpression(expr, model, observedExceptions);

        if (method.Body is null)
            return false;

        var stmts = method.Body.Statements;
        if (stmts.Count == 0)
            return true;

        if (stmts.Count == 1)
        {
            return stmts[0] switch
            {
                ReturnStatementSyntax ret => ret.Expression is null || IsTrivialExpression(ret.Expression, model, observedExceptions),
                ThrowStatementSyntax thr => !IsObservedExceptionThrow(thr.Expression, model, observedExceptions),
                _ => false,
            };
        }

        return false;
    }

    private static bool IsTrivialExpression(
        ExpressionSyntax expr,
        SemanticModel model,
        HashSet<string> observedExceptions) => expr switch
    {
        LiteralExpressionSyntax => true,
        DefaultExpressionSyntax => true,
        ThrowExpressionSyntax thr => !IsObservedExceptionThrow(thr.Expression, model, observedExceptions),
        PrefixUnaryExpressionSyntax u when
            u.OperatorToken.IsKind(SyntaxKind.MinusToken) &&
            u.Operand is LiteralExpressionSyntax => true,
        _ => false,
    };

    private static bool IsObservedExceptionThrow(
        ExpressionSyntax? thrownExpression,
        SemanticModel model,
        HashSet<string> observedExceptions)
    {
        if (thrownExpression is null || observedExceptions.Count == 0)
            return false;

        var typeName = model.GetTypeInfo(thrownExpression).Type?.Name;
        if (typeName is null && thrownExpression is ObjectCreationExpressionSyntax explicitCreate)
            typeName = ExtractSimpleTypeName(explicitCreate.Type);

        return typeName is not null && observedExceptions.Contains(typeName);
    }
}
