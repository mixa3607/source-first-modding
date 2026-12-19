using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Sfm.Tools.Services.Reconstruction.Analysis;

public static class SemanticPitfallScanner
{
    public static void Scan(SyntaxNode root, SemanticModel model, List<ArtifactIssue> issues, bool isMono = false)
    {
        // 1. Classic Cpp2IL 12-byte Vector3 copy artifact: `<vec> = <Vector3 expr>; <vec>.z = 0f;`
        //    (without writing .x/.y, where RHS is a non-default/non-constructor Vector3 expression).
        foreach (var block in root.DescendantNodes().OfType<BlockSyntax>())
        {
            if (!isMono)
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
            }

            // 2. Unity Rect.xMin/yMin mutation before width/height read/write in same block corrupts width/height.
            CheckRectMinMutation(block, model, issues);
        }

        // 3. Unreachable code / constant-false dead-code blocks via Roslyn's built-in CS0162 diagnostic.
        CheckUnreachableCodeDiagnostics(root, model, issues, isMono);

        // 4. Thin forwarding overload dropping a parameter while target overload accepts more parameters (optional args).
        foreach (var method in root.DescendantNodes().OfType<MethodDeclarationSyntax>())
            CheckUnusedForwardingParameter(method, model, issues);

        // 6. Activator.CreateInstance(Type, bool, bool) silently binds to Activator.CreateInstance(Type, params object[])
        //    when an LLM copies mscorlib's internal (Type, bool nonPublic, bool wrapExceptions) overload from native IL2CPP.
        foreach (var inv in root.DescendantNodes().OfType<InvocationExpressionSyntax>())
        {
            if (inv.ArgumentList.Arguments.Count == 3 &&
                model.GetSymbolInfo(inv).Symbol is IMethodSymbol
                {
                    Name: "CreateInstance",
                    ContainingType: { Name: "Activator", ContainingNamespace: { Name: "System", ContainingNamespace.IsGlobalNamespace: true, }, },
                    Parameters: [_, { IsParams: true, },],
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

    private static void CheckUnreachableCodeDiagnostics(
        SyntaxNode root,
        SemanticModel model,
        List<ArtifactIssue> issues,
        bool isMono)
    {
        foreach (var diag in model.Compilation.GetDiagnostics())
        {
            if (diag.Id != "CS0162" || diag.Location.SourceTree != root.SyntaxTree)
                continue;

            var stmt = root.FindNode(diag.Location.SourceSpan).FirstAncestorOrSelf<StatementSyntax>();
            var isConstantFalseBranch = stmt?.Parent is IfStatementSyntax or WhileStatementSyntax ||
                                        stmt?.Parent is BlockSyntax { Parent: IfStatementSyntax or WhileStatementSyntax, };
            if (isMono && isConstantFalseBranch)
                continue;

            var lineNum = diag.Location.GetLineSpan().StartLinePosition.Line + 1;
            var rule = isConstantFalseBranch ? "ConstantFalseBranch" : "UnreachableStatement";
            issues.Add(new ArtifactIssue(lineNum, rule, diag.GetMessage()));
        }
    }
}
