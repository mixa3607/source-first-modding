using System.Text.RegularExpressions;
using JetBrains.Annotations;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Sfm.Tools.Services.Roslyn;

namespace Sfm.Tools.Services.Reconstruction.Analysis;

[UsedImplicitly(ImplicitUseTargetFlags.WithMembers)]
public sealed record ArtifactIssue(int Line, string Rule, string Message);

public interface IArtifactScanner
{
    Dictionary<string, int> ScanTriagePatterns(string sourceText);

    (List<ArtifactIssue> Issues, HashSet<string> UnresolvedGenericExceptionMethods) Scan(
        string sourceText,
        SyntaxTree syntaxTree,
        CSharpCompilation compilation,
        Dictionary<string, long> methodSizes,
        HashSet<string> pureNoopMethods,
        string? targetFullType = null,
        bool allowUnsafe = false,
        IReadOnlySet<string>? observedExceptions = null,
        bool isMono = false);
}

public sealed class ArtifactScanner : IArtifactScanner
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

    private static readonly (string Name, Regex Pattern)[] LineRules =
    [
        ("Cpp2ILInjected", new Regex(@"\b(?:Cpp2ILInjected|Cpp2ILHelpers)\w*", RegexOptions.Compiled)),
        (Rules.NoteDecompilerIssue, new Regex(@"\bNoteDecompilerIssue\w*", RegexOptions.Compiled)),
        (Rules.IlSpyError,
            new Regex("Error decompiling|ILSpy could not decompile|Abort transformation to avoid stack overflow",
                RegexOptions.Compiled)),
        ("ILLabel",
            new Regex(@"\bgoto\s+IL_[0-9A-Fa-f]+|//\s*IL_[0-9A-Fa-f]+:|\bIL_[0-9A-Fa-f]{4,}\s*:",
                RegexOptions.Compiled)),
        ("FindEntry", new Regex(@"\.FindEntry\s*\(", RegexOptions.Compiled)),
        ("MangledCompilerName", new Regex(@"_003[CE]|_002[1E]|_007C|\bCS_0024", RegexOptions.Compiled)),
        ("DeadNullThrow", new Regex(@"throw\s+new\s+NullReferenceException\s*\(", RegexOptions.Compiled)),
        (Rules.MissingMethodThrow, new Regex(@"\bnew\s+MissingMethodException\s*\(", RegexOptions.Compiled)),
        (Rules.DecompilationFailed,
            new Regex(@"\bnew\s+(?:System\.)?Exception\s*\(\s*""Decompilation failed:", RegexOptions.Compiled)),
        (Rules.NullReceiverCall, new Regex(@"\(\([^)\n]+\)null\)\.", RegexOptions.Compiled)),
        (Rules.UnmanagedMemoryLoad,
            new Regex(@"Unmanaged memory (?:load|store)", RegexOptions.Compiled)),
        (Rules.UnsafeArtifact, new Regex(@"\bUnsafe\.As\s*<", RegexOptions.Compiled)),
        ("SimdZeroArtifact", new Regex(@"(?<![0-9.])0f\s*\*|\*\s*0f(?![0-9A-Za-z_])", RegexOptions.Compiled)),
        ("BackingFieldArtifact", new Regex(@"__BackingField\b", RegexOptions.Compiled)),
        ("PropertyAccessorArtifact", new Regex(@"\.(?:get|set)_Item\s*\(", RegexOptions.Compiled)),
        ("RawIdaPseudocode",
            new Regex(@"\b(?:__int64|_QWORD|_DWORD|sub_[0-9A-Fa-f]{6,})\b|->fields\.", RegexOptions.Compiled)),
        ("HardcodedMetadataToken",
            new Regex(@"\.Resolve(?:Method|Field|Member|Type|Signature)\s*\(\s*(?:0x[0-9A-Fa-f]+|\d+)", RegexOptions.Compiled)),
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

    private static readonly (string Name, Regex Pattern)[] TriageSilentRules =
    [
        (Rules.DiscardedOut, new Regex(@"\bout\s+[A-Za-z0-9_.<>]+\s+_\b", RegexOptions.Compiled)),
        (Rules.PtrDerefCast, new Regex(@"\*\([^)\n]+\*\)\(&", RegexOptions.Compiled)),
        (Rules.ConstCondBranch,
            new Regex(@"\bif\s*\(\s*(?:true|false|\(nint\)0\s*[!=]=\s*0|0\s*[!=<>]=\s*0)\s*\)",
                RegexOptions.Compiled)),
        (Rules.EmptyIf, new Regex(@"\bif\s*\([^\n]+\)\s*\{\s*\}(?!\s*else\b)", RegexOptions.Compiled)),
    ];

    private static readonly Regex NullLocalDeclarationRegex = new(
        @"^\s+([A-Za-z0-9_.<>`\[\]]+)\s+([A-Za-z0-9_]+)\s*=\s*null;$",
        RegexOptions.Compiled);

    public Dictionary<string, int> ScanTriagePatterns(string sourceText)
    {
        var counts = new Dictionary<string, int>(StringComparer.Ordinal);

        void Increment(string name, int delta = 1)
        {
            if (delta <= 0)
                return;
            counts[name] = counts.TryGetValue(name, out var existing) ? existing + delta : delta;
        }

        var lines = sourceText.Split('\n');
        for (var i = 0; i < lines.Length; i++)
        {
            var line = lines[i];
            foreach (var (name, regex) in LineRules)
            {
                if (name == "Cpp2ILInjected" &&
                    (line.Contains("NoteDecompilerIssue", StringComparison.Ordinal) ||
                     line.TrimStart().StartsWith("using ", StringComparison.Ordinal)))
                {
                    continue;
                }

                if (!regex.IsMatch(line))
                    continue;
                Increment(name);
            }

            foreach (var (name, regex) in TriageSilentRules)
            {
                if (regex.IsMatch(line))
                    Increment(name);
            }

            if (i < lines.Length - 1)
            {
                var nullDecl = NullLocalDeclarationRegex.Match(line);
                if (nullDecl.Success)
                {
                    var varName = Regex.Escape(nullDecl.Groups[2].Value);
                    var limit = Math.Min(lines.Length, i + 6);
                    for (var j = i + 1; j < limit; j++)
                    {
                        var later = lines[j];
                        if (Regex.IsMatch(later, $@"\b{varName}\s*=") && !Regex.IsMatch(later, $@"\b{varName}\s*=="))
                            break;
                        if (Regex.IsMatch(later, $@"\b{varName}\."))
                        {
                            Increment(Rules.NullInitDeref);
                            break;
                        }
                    }
                }
            }
        }

        return counts;
    }

    public (List<ArtifactIssue> Issues, HashSet<string> UnresolvedGenericExceptionMethods) Scan(
        string sourceText,
        SyntaxTree syntaxTree,
        CSharpCompilation compilation,
        Dictionary<string, long> methodSizes,
        HashSet<string> pureNoopMethods,
        string? targetFullType = null,
        bool allowUnsafe = false,
        IReadOnlySet<string>? observedExceptions = null,
        bool isMono = false)
    {
        var observed = observedExceptions is not null
            ? new HashSet<string>(observedExceptions, StringComparer.Ordinal)
            : new HashSet<string>(StringComparer.Ordinal);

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
                if (name == "DeadNullThrow" && observed.Contains("NullReferenceException"))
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
            if (observed.Contains(typeName))
                continue;

            var lineNum = creation.GetLocation().GetLineSpan().StartLinePosition.Line + 1;
            issues.Add(new ArtifactIssue(lineNum, "StubException", creation.ToString()));
            if (FindEnclosingGenericMethodName(creation) is { } genericMethod)
                unresolvedGenericExceptionMethods.Add(genericMethod);
        }

        foreach (var token in root.DescendantTokens())
        {
            if (!allowUnsafe && token.IsKind(SyntaxKind.UnsafeKeyword))
            {
                var lineNum = token.GetLocation().GetLineSpan().StartLinePosition.Line + 1;
                issues.Add(new ArtifactIssue(lineNum, "UnsafeCode",
                    "Game classes must not use 'unsafe' blocks or modifiers; reconstruct proper managed types/variables."));
            }

            if (token.IsKind(SyntaxKind.IdentifierToken) &&
                (TypeNameHelper.HasInvisibleFormatChars(token.ValueText) ||
                 TypeNameHelper.HasHexEscapedFormatChars(token.ValueText)))
            {
                var lineNum = token.GetLocation().GetLineSpan().StartLinePosition.Line + 1;
                issues.Add(new ArtifactIssue(lineNum, "ObfuscatedIdentifier",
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
                var location = isMono ? "in assembly" : "in GameAssembly.dll";
                issues.Add(new ArtifactIssue(
                    lineNum,
                    "NonEmptyNativeNoop",
                    $"Method '{mName}' is an empty 'ret' no-op {location}; keep its body empty instead of inventing calls."));
                continue;
            }

            var minSizeForStubCheck = isMono ? 16 : 48;
            if (!methodSizes.TryGetValue(key, out var nativeSize) || nativeSize <= minSizeForStubCheck)
                continue;

            if (IsTrivialStubBody(method, model, observed))
            {
                var lineNum = method.GetLocation().GetLineSpan().StartLinePosition.Line + 1;
                var sizeKind = isMono ? "CIL" : "native";
                issues.Add(new ArtifactIssue(lineNum, "TrivialStubBody",
                    $"Method '{mName}' has {sizeKind} size {nativeSize} bytes but an empty or trivial constant-return body."));
            }
        }

        ScanPreprocessorAndTriviaEvasion(root, issues);
        SemanticPitfallScanner.Scan(root, model, issues, isMono);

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

    private static bool HasBackedExternAttribute(IMethodSymbol? symbol) =>
        symbol is not null &&
        (RoslynSymbolHelper.HasDllImportAttribute(symbol) || RoslynSymbolHelper.IsInternalCallMethod(symbol));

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
