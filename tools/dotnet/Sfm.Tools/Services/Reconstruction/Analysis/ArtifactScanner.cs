using JetBrains.Annotations;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Sfm.Tools.Services.Roslyn;

namespace Sfm.Tools.Services.Reconstruction.Analysis;

[UsedImplicitly(ImplicitUseTargetFlags.WithMembers)]
public sealed record ArtifactIssue(int Line, string Rule, string Message);

public sealed class ArtifactScanner
{
    public static class Rules
    {
        public const string NoteDecompilerIssue = "NoteDecompilerIssue";
        public const string IlSpyError = "ILSpyError";
        public const string MissingMethodThrow = "MissingMethodThrow";
        public const string DecompilationFailed = "DecompilationFailed";
        public const string NullReceiverCall = "NullReceiverCall";
        public const string UnmanagedMemoryLoad = "UnmanagedMemoryLoad";
        public const string UnsafeArtifact = "UnsafeArtifact";
        public const string NullInitDeref = "NullInitDeref";
        public const string DiscardedOut = "DiscardedOut";
        public const string PtrDerefCast = "PtrDerefCast";
        public const string ConstCondBranch = "ConstCondBranch";
        public const string EmptyIf = "EmptyIf";
    }

    public Dictionary<string, int> ScanTriagePatterns(SyntaxTree syntaxTree)
    {
        var counts = new Dictionary<string, int>(StringComparer.Ordinal);
        var walker = new ArtifactSyntaxWalker(
            triageMode: true,
            observedExceptions: null,
            onHit: (rule, _, _) => counts[rule] = counts.TryGetValue(rule, out var existing) ? existing + 1 : 1);
        walker.Visit(syntaxTree.GetRoot());
        return counts;
    }

    public (List<ArtifactIssue> Issues, HashSet<string> UnresolvedGenericExceptionMethods) Scan(
        SyntaxTree syntaxTree,
        CSharpCompilation compilation,
        Dictionary<string, long> methodSizes,
        HashSet<string> pureNoopMethods,
        string? targetFullType = null,
        bool allowUnsafe = false,
        IReadOnlySet<string>? observedExceptions = null,
        bool isMono = false)
    {
        var issues = new List<ArtifactIssue>();
        var unresolvedGenericExceptionMethods = new HashSet<string>(StringComparer.Ordinal);
        var root = syntaxTree.GetRoot();
        var model = compilation.GetSemanticModel(syntaxTree);

        var walker = new ArtifactSyntaxWalker(
            triageMode: false,
            observedExceptions: observedExceptions,
            onHit: (rule, line, message) => issues.Add(new ArtifactIssue(line, rule, message)),
            onGenericExceptionMethod: methodName => unresolvedGenericExceptionMethods.Add(methodName));
        walker.Visit(root);

        // AST check for NotImplementedException / NotSupportedException creation (ignores comments and using aliases)
        foreach (var creation in root.DescendantNodes().OfType<BaseObjectCreationExpressionSyntax>())
        {
            var typeName = model.GetTypeInfo(creation).Type?.Name;
            if (typeName is null && creation is ObjectCreationExpressionSyntax explicitCreate)
                typeName = ExtractSimpleTypeName(explicitCreate.Type);

            if (typeName is not ("NotImplementedException" or "NotSupportedException"))
                continue;
            if (observedExceptions?.Contains(typeName) == true)
                continue;

            var lineNum = GetLineNumber(creation);
            issues.Add(new ArtifactIssue(lineNum, "StubException", creation.ToString()));
            if (FindEnclosingGenericMethodName(creation) is { } genericMethod)
                unresolvedGenericExceptionMethods.Add(genericMethod);
        }

        foreach (var token in root.DescendantTokens())
        {
            if (!allowUnsafe && token.IsKind(SyntaxKind.UnsafeKeyword))
            {
                issues.Add(new ArtifactIssue(GetLineNumber(token), "UnsafeCode",
                    "Game classes must not use 'unsafe' blocks or modifiers; reconstruct proper managed types/variables."));
            }

            if (token.IsKind(SyntaxKind.IdentifierToken) &&
                (TypeNameHelper.HasInvisibleFormatChars(token.ValueText) ||
                 TypeNameHelper.HasHexEscapedFormatChars(token.ValueText)))
            {
                issues.Add(new ArtifactIssue(GetLineNumber(token), "ObfuscatedIdentifier",
                    $"Identifier '{token.ValueText}' is an obfuscator proxy or hex-escaped invisible-Unicode name; inline proxy calls and give obfuscated private helpers clean names."));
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

            var declName = symbol?.Name ?? decl.Kind().ToString();
            issues.Add(new ArtifactIssue(
                GetLineNumber(decl),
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
                var location = isMono ? "in assembly" : "in GameAssembly.dll";
                issues.Add(new ArtifactIssue(
                    GetLineNumber(method),
                    "NonEmptyNativeNoop",
                    $"Method '{mName}' is an empty 'ret' no-op {location}; keep its body empty instead of inventing calls."));
                continue;
            }

            var minSizeForStubCheck = isMono ? 16 : 48;
            if (!methodSizes.TryGetValue(key, out var nativeSize) || nativeSize <= minSizeForStubCheck)
                continue;

            if (IsTrivialStubBody(method, model, observedExceptions))
            {
                var sizeKind = isMono ? "CIL" : "native";
                issues.Add(new ArtifactIssue(GetLineNumber(method), "TrivialStubBody",
                    $"Method '{mName}' has {sizeKind} size {nativeSize} bytes but an empty or trivial constant-return body."));
            }
        }

        ScanDisabledPreprocessorBlocks(root, issues);
        SemanticPitfallScanner.Scan(root, model, issues, isMono);

        return (issues, unresolvedGenericExceptionMethods);
    }

    private sealed class ArtifactSyntaxWalker(
        bool triageMode,
        IReadOnlySet<string>? observedExceptions,
        Action<string, int, string> onHit,
        Action<string>? onGenericExceptionMethod = null) : CSharpSyntaxWalker(SyntaxWalkerDepth.StructuredTrivia)
    {
        private readonly bool _triageMode = triageMode;
        private readonly IReadOnlySet<string>? _observedExceptions = observedExceptions;
        private readonly Action<string, int, string> _onHit = onHit;
        private readonly Action<string>? _onGenericExceptionMethod = onGenericExceptionMethod;

        public override void VisitToken(SyntaxToken token)
        {
            if (token.IsKind(SyntaxKind.IdentifierToken))
                InspectIdentifierToken(token, GetLineNumber(token), token.Parent?.ToString().Trim() ?? token.Text);

            base.VisitToken(token);
        }

        private void InspectIdentifierToken(SyntaxToken token, int lineNum, string message)
        {
            var text = token.ValueText;
            if (text.StartsWith("NoteDecompilerIssue", StringComparison.Ordinal))
            {
                _onHit(Rules.NoteDecompilerIssue, lineNum, message);
            }
            else if (text.StartsWith("Cpp2ILInjected", StringComparison.Ordinal) ||
                     text.StartsWith("Cpp2ILHelpers", StringComparison.Ordinal))
            {
                if (!_triageMode || !IsIgnoredTriageCpp2IlReference(token))
                    _onHit("Cpp2ILInjected", lineNum, message);
            }

            if (HasMangledCompilerMarker(text))
                _onHit("MangledCompilerName", lineNum, message);

            if (text.EndsWith("__BackingField", StringComparison.Ordinal))
                _onHit("BackingFieldArtifact", lineNum, message);

            if (text is "__int64" or "_QWORD" or "_DWORD" || IsIdaSubName(text))
                _onHit("RawIdaPseudocode", lineNum, message);
        }

        public override void VisitTrivia(SyntaxTrivia trivia)
        {
            if (trivia.IsKind(SyntaxKind.DisabledTextTrivia))
            {
                var baseLine = trivia.GetLocation().GetLineSpan().StartLinePosition.Line + 1;
                foreach (var disabledToken in SyntaxFactory.ParseTokens(trivia.ToString()))
                {
                    if (disabledToken.IsKind(SyntaxKind.IdentifierToken))
                        InspectIdentifierToken(disabledToken, baseLine, disabledToken.Text);
                }
            }
            else if (trivia.IsKind(SyntaxKind.SingleLineCommentTrivia) ||
                trivia.IsKind(SyntaxKind.MultiLineCommentTrivia))
            {
                var text = trivia.ToString();
                if (text.Contains("Error decompiling", StringComparison.Ordinal) ||
                    text.Contains("ILSpy could not decompile", StringComparison.Ordinal) ||
                    text.Contains("Abort transformation to avoid stack overflow", StringComparison.Ordinal))
                {
                    Report(Rules.IlSpyError, trivia, text.Trim());
                }

                if (text.Contains("Unmanaged memory load", StringComparison.Ordinal) ||
                    text.Contains("Unmanaged memory store", StringComparison.Ordinal))
                {
                    Report(Rules.UnmanagedMemoryLoad, trivia, text.Trim());
                }

                if (ContainsIlLabelComment(text))
                    Report("ILLabel", trivia, text.Trim());

                if (ContainsUnresolvedComment(text))
                    Report("UnresolvedMarker", trivia, text.Trim());
            }

            base.VisitTrivia(trivia);
        }

        public override void VisitGotoStatement(GotoStatementSyntax node)
        {
            if (node.Expression is IdentifierNameSyntax id && IsIlLabelName(id.Identifier.ValueText, minHexDigits: 1))
                Report("ILLabel", node);

            base.VisitGotoStatement(node);
        }

        public override void VisitLabeledStatement(LabeledStatementSyntax node)
        {
            if (IsIlLabelName(node.Identifier.ValueText, minHexDigits: 4))
                Report("ILLabel", node);

            base.VisitLabeledStatement(node);
        }

        public override void VisitInvocationExpression(InvocationExpressionSyntax node)
        {
            if (node.Expression is MemberAccessExpressionSyntax ma)
            {
                var name = ma.Name.Identifier.ValueText;
                if (name == "FindEntry")
                    Report("FindEntry", node);
                else if (name is "get_Item" or "set_Item")
                    Report("PropertyAccessorArtifact", node);
                else if (name is "ResolveMethod" or "ResolveField" or "ResolveMember" or "ResolveType" or "ResolveSignature" &&
                         node.ArgumentList.Arguments.Count > 0 &&
                         UnwrapParens(node.ArgumentList.Arguments[0].Expression) is LiteralExpressionSyntax lit &&
                         lit.IsKind(SyntaxKind.NumericLiteralExpression))
                {
                    Report("HardcodedMetadataToken", node);
                }
            }

            base.VisitInvocationExpression(node);
        }

        public override void VisitMemberAccessExpression(MemberAccessExpressionSyntax node)
        {
            if (node.IsKind(SyntaxKind.PointerMemberAccessExpression) &&
                node.Name.Identifier.ValueText == "fields")
            {
                Report("RawIdaPseudocode", node);
            }

            if (UnwrapParens(node.Expression) is CastExpressionSyntax cast &&
                UnwrapParens(cast.Expression).IsKind(SyntaxKind.NullLiteralExpression))
            {
                Report(Rules.NullReceiverCall, node);
            }

            if (node.Name is GenericNameSyntax { Identifier.ValueText: "As" } &&
                ExtractSimpleExpressionName(node.Expression) == "Unsafe")
            {
                Report(Rules.UnsafeArtifact, node);
            }

            base.VisitMemberAccessExpression(node);
        }

        public override void VisitObjectCreationExpression(ObjectCreationExpressionSyntax node)
        {
            var simpleType = ExtractSimpleTypeName(node.Type);
            if (simpleType == "MissingMethodException")
            {
                Report(Rules.MissingMethodThrow, node);
            }
            else if (simpleType == "Exception" &&
                     node.ArgumentList is { Arguments.Count: > 0 } args &&
                     UnwrapParens(args.Arguments[0].Expression) is LiteralExpressionSyntax
                     {
                         Token.ValueText: var strVal,
                     } lit &&
                     lit.IsKind(SyntaxKind.StringLiteralExpression) &&
                     strVal.StartsWith("Decompilation failed:", StringComparison.Ordinal))
            {
                Report(Rules.DecompilationFailed, node);
            }
            else if (simpleType == "NullReferenceException" &&
                     (node.ArgumentList is null || node.ArgumentList.Arguments.Count == 0) &&
                     IsDirectThrowTarget(node) &&
                     _observedExceptions?.Contains("NullReferenceException") != true)
            {
                Report("DeadNullThrow", node);
                if (FindEnclosingGenericMethodName(node) is { } genericMethod)
                    _onGenericExceptionMethod?.Invoke(genericMethod);
            }

            base.VisitObjectCreationExpression(node);
        }

        public override void VisitBinaryExpression(BinaryExpressionSyntax node)
        {
            if (node.IsKind(SyntaxKind.MultiplyExpression) &&
                (IsZeroFloatLiteral(node.Left) || IsZeroFloatLiteral(node.Right)))
            {
                Report("SimdZeroArtifact", node);
            }

            base.VisitBinaryExpression(node);
        }

        public override void VisitArgument(ArgumentSyntax node)
        {
            if (_triageMode &&
                node.RefKindKeyword.IsKind(SyntaxKind.OutKeyword) &&
                node.Expression is DeclarationExpressionSyntax { Designation: DiscardDesignationSyntax })
            {
                Report(Rules.DiscardedOut, node);
            }

            base.VisitArgument(node);
        }

        public override void VisitPrefixUnaryExpression(PrefixUnaryExpressionSyntax node)
        {
            if (_triageMode &&
                node.IsKind(SyntaxKind.PointerIndirectionExpression) &&
                UnwrapParens(node.Operand) is CastExpressionSyntax { Type: PointerTypeSyntax, Expression: var castExpr } &&
                UnwrapParens(castExpr) is PrefixUnaryExpressionSyntax unary &&
                unary.IsKind(SyntaxKind.AddressOfExpression))
            {
                Report(Rules.PtrDerefCast, node);
            }

            base.VisitPrefixUnaryExpression(node);
        }

        public override void VisitIfStatement(IfStatementSyntax node)
        {
            if (_triageMode)
            {
                if (IsConstantBranchCondition(node.Condition))
                    Report(Rules.ConstCondBranch, node);

                if (node.Else is null && node.Statement is BlockSyntax { Statements.Count: 0 })
                    Report(Rules.EmptyIf, node);
            }

            base.VisitIfStatement(node);
        }

        public override void VisitBlock(BlockSyntax node)
        {
            if (_triageMode)
                ScanNullInitDerefs(node);

            base.VisitBlock(node);
        }

        private void ScanNullInitDerefs(BlockSyntax block)
        {
            var statements = block.Statements;
            for (var i = 0; i < statements.Count - 1; i++)
            {
                if (statements[i] is not LocalDeclarationStatementSyntax localDecl)
                    continue;

                foreach (var variable in localDecl.Declaration.Variables)
                {
                    if (variable.Initializer is null ||
                        !UnwrapParens(variable.Initializer.Value).IsKind(SyntaxKind.NullLiteralExpression))
                    {
                        continue;
                    }

                    var varName = variable.Identifier.ValueText;
                    var limit = Math.Min(statements.Count, i + 6);
                    for (var j = i + 1; j < limit; j++)
                    {
                        var later = statements[j];
                        if (AssignsVariable(later, varName))
                            break;
                        if (DereferencesVariable(later, varName))
                        {
                            Report(Rules.NullInitDeref, later);
                            break;
                        }
                    }
                }
            }
        }

        private void Report(string rule, SyntaxNode node) =>
            _onHit(rule, GetLineNumber(node), node.ToString().Trim());

        private void Report(string rule, SyntaxTrivia trivia, string message) =>
            _onHit(rule, trivia.GetLocation().GetLineSpan().StartLinePosition.Line + 1, message);

        private static bool IsIgnoredTriageCpp2IlReference(SyntaxToken token)
        {
            for (var cur = token.Parent; cur is not null; cur = cur.Parent)
            {
                if (cur is UsingDirectiveSyntax)
                    return true;
                if (cur is InvocationExpressionSyntax inv &&
                    inv.Expression is MemberAccessExpressionSyntax ma &&
                    ma.Name.Identifier.ValueText.StartsWith("NoteDecompilerIssue", StringComparison.Ordinal))
                {
                    return true;
                }
            }

            return false;
        }

        private static bool HasMangledCompilerMarker(string text) =>
            text.Contains("_003C", StringComparison.Ordinal) ||
            text.Contains("_003E", StringComparison.Ordinal) ||
            text.Contains("_0021", StringComparison.Ordinal) ||
            text.Contains("_002E", StringComparison.Ordinal) ||
            text.Contains("_007C", StringComparison.Ordinal) ||
            text.StartsWith("CS_0024", StringComparison.Ordinal);

        private static bool IsIdaSubName(string text)
        {
            if (text.Length < 10 || !text.StartsWith("sub_", StringComparison.Ordinal))
                return false;

            for (var i = 4; i < text.Length; i++)
            {
                if (!Uri.IsHexDigit(text[i]))
                    return false;
            }

            return true;
        }

        private static bool IsIlLabelName(string text, int minHexDigits)
        {
            if (text.Length < 3 + minHexDigits || !text.StartsWith("IL_", StringComparison.Ordinal))
                return false;

            for (var i = 3; i < text.Length; i++)
            {
                if (!Uri.IsHexDigit(text[i]))
                    return false;
            }

            return true;
        }

        private static bool ContainsIlLabelComment(string commentText)
        {
            var span = commentText.AsSpan().TrimStart();
            if (!span.StartsWith("//", StringComparison.Ordinal))
                return false;
            span = span[2..].TrimStart();
            if (!span.StartsWith("IL_", StringComparison.Ordinal))
                return false;
            var i = 3;
            while (i < span.Length && Uri.IsHexDigit(span[i]))
                i++;
            return i > 3 && i < span.Length && span[i] == ':';
        }

        private static bool ContainsUnresolvedComment(string commentText)
        {
            var span = commentText.AsSpan().TrimStart();
            if (span.StartsWith("//", StringComparison.Ordinal))
            {
                var afterSlashes = span[2..].TrimStart();
                if (afterSlashes.StartsWith("Unresolved", StringComparison.OrdinalIgnoreCase))
                {
                    var rest = afterSlashes["Unresolved".Length..].TrimStart();
                    if (rest.Length > 0 && rest[0] == ':')
                        return true;
                }
            }

            return ContainsWholeWordIgnoreCase(span, "TODO") || ContainsWholeWordIgnoreCase(span, "FIXME");
        }

        private static bool ContainsWholeWordIgnoreCase(ReadOnlySpan<char> text, string word)
        {
            var start = 0;
            while (start <= text.Length - word.Length)
            {
                var idx = text[start..].IndexOf(word, StringComparison.OrdinalIgnoreCase);
                if (idx < 0)
                    return false;
                var abs = start + idx;
                var beforeOk = abs == 0 || !IsWordChar(text[abs - 1]);
                var afterIdx = abs + word.Length;
                var afterOk = afterIdx >= text.Length || !IsWordChar(text[afterIdx]);
                if (beforeOk && afterOk)
                    return true;
                start = abs + 1;
            }

            return false;
        }

        private static bool IsWordChar(char c) => char.IsLetterOrDigit(c) || c == '_';

        private static bool IsDirectThrowTarget(ObjectCreationExpressionSyntax node)
        {
            SyntaxNode? cur = node;
            while (cur.Parent is ParenthesizedExpressionSyntax)
                cur = cur.Parent;
            return cur.Parent is ThrowStatementSyntax or ThrowExpressionSyntax;
        }

        private static bool IsZeroFloatLiteral(ExpressionSyntax expr) =>
            UnwrapParens(expr) is LiteralExpressionSyntax lit &&
            lit.IsKind(SyntaxKind.NumericLiteralExpression) &&
            lit.Token.Text is "0f" or "0F";

        private static bool IsConstantBranchCondition(ExpressionSyntax condition)
        {
            var expr = UnwrapParens(condition);
            if (expr.IsKind(SyntaxKind.TrueLiteralExpression) || expr.IsKind(SyntaxKind.FalseLiteralExpression))
                return true;

            if (expr is BinaryExpressionSyntax bin &&
                bin.Kind() is SyntaxKind.EqualsExpression or SyntaxKind.NotEqualsExpression
                    or SyntaxKind.LessThanOrEqualExpression or SyntaxKind.GreaterThanOrEqualExpression &&
                IsZeroOrNintZero(bin.Left) &&
                IsZeroOrNintZero(bin.Right))
            {
                return true;
            }

            return false;
        }

        private static bool IsZeroOrNintZero(ExpressionSyntax expr)
        {
            var inner = UnwrapParens(expr);
            if (inner is CastExpressionSyntax { Type: IdentifierNameSyntax { Identifier.ValueText: "nint" }, Expression: var ce })
                inner = UnwrapParens(ce);
            return inner is LiteralExpressionSyntax lit &&
                   lit.IsKind(SyntaxKind.NumericLiteralExpression) &&
                   lit.Token.Text == "0";
        }

        private static bool AssignsVariable(StatementSyntax stmt, string varName) =>
            stmt.DescendantNodes().OfType<AssignmentExpressionSyntax>()
                .Any(a => a.Left is IdentifierNameSyntax id && string.Equals(id.Identifier.ValueText, varName, StringComparison.Ordinal));

        private static bool DereferencesVariable(StatementSyntax stmt, string varName) =>
            stmt.DescendantNodes().OfType<MemberAccessExpressionSyntax>()
                .Any(ma => ma.Expression is IdentifierNameSyntax id && string.Equals(id.Identifier.ValueText, varName, StringComparison.Ordinal));

        private static string? ExtractSimpleExpressionName(ExpressionSyntax expr) => expr switch
        {
            IdentifierNameSyntax id => id.Identifier.ValueText,
            MemberAccessExpressionSyntax ma => ma.Name.Identifier.ValueText,
            _ => null,
        };
    }

    private static ExpressionSyntax UnwrapParens(ExpressionSyntax expr)
    {
        while (expr is ParenthesizedExpressionSyntax paren)
            expr = paren.Expression;
        return expr;
    }

    private static int GetLineNumber(SyntaxNode node) =>
        node.GetLocation().GetLineSpan().StartLinePosition.Line + 1;

    private static int GetLineNumber(SyntaxToken token) =>
        token.GetLocation().GetLineSpan().StartLinePosition.Line + 1;

    private static void ScanDisabledPreprocessorBlocks(SyntaxNode root, List<ArtifactIssue> issues)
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
            }
        }
    }

    private static bool IsConstantFalseDirectiveCondition(ExpressionSyntax condition)
    {
        condition = UnwrapParens(condition);
        return condition switch
        {
            LiteralExpressionSyntax lit =>
                lit.IsKind(SyntaxKind.FalseLiteralExpression) || lit.Token.ValueText == "0",
            IdentifierNameSyntax id =>
                string.Equals(id.Identifier.ValueText, "FALSE", StringComparison.OrdinalIgnoreCase) ||
                id.Identifier.ValueText == "0",
            PrefixUnaryExpressionSyntax { RawKind: (int)SyntaxKind.LogicalNotExpression, Operand: var op } =>
                IsConstantTrueDirectiveCondition(op),
            _ => false,
        };
    }

    private static bool IsConstantTrueDirectiveCondition(ExpressionSyntax condition)
    {
        condition = UnwrapParens(condition);
        return condition switch
        {
            LiteralExpressionSyntax lit =>
                lit.IsKind(SyntaxKind.TrueLiteralExpression) || lit.Token.ValueText == "1",
            IdentifierNameSyntax id =>
                string.Equals(id.Identifier.ValueText, "TRUE", StringComparison.OrdinalIgnoreCase) ||
                id.Identifier.ValueText == "1",
            PrefixUnaryExpressionSyntax { RawKind: (int)SyntaxKind.LogicalNotExpression, Operand: var op } =>
                IsConstantFalseDirectiveCondition(op),
            _ => false,
        };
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

    private static bool IsPureEmptyVoidBody(MethodDeclarationSyntax method)
    {
        if (method.ExpressionBody is not null)
            return false;

        if (method.Body is null)
            return true;

        var stmts = method.Body.Statements;
        return stmts is [] or [ReturnStatementSyntax { Expression: null, },];
    }

    private static bool HasBackedExternAttribute(IMethodSymbol? symbol) =>
        symbol is not null &&
        (RoslynSymbolHelper.HasDllImportAttribute(symbol) || RoslynSymbolHelper.IsInternalCallMethod(symbol));

    private static bool IsTrivialStubBody(
        MethodDeclarationSyntax method,
        SemanticModel model,
        IReadOnlySet<string>? observedExceptions)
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
        IReadOnlySet<string>? observedExceptions) => expr switch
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
        IReadOnlySet<string>? observedExceptions)
    {
        if (thrownExpression is null || observedExceptions is not { Count: > 0, })
            return false;

        var typeName = model.GetTypeInfo(thrownExpression).Type?.Name;
        if (typeName is null && thrownExpression is ObjectCreationExpressionSyntax explicitCreate)
            typeName = ExtractSimpleTypeName(explicitCreate.Type);

        return typeName is not null && observedExceptions.Contains(typeName);
    }
}
