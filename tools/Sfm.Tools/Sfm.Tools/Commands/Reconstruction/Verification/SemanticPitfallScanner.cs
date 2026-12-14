using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Sfm.Tools.Commands.Reconstruction.Verification;

internal static class SemanticPitfallScanner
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

            // 3. Direct unreachable statement following unconditional return/throw/break/continue in same block.
            CheckUnreachableStatements(block, issues);
        }

        // 4. Constant-false if (false) / while (false) dead-code blocks (IL2CPP only; impossible in compiled IL2CPP).
        if (!isMono)
            CheckConstantFalseBranches(root, issues);

        // 5. Thin forwarding overload dropping a parameter while target overload accepts more parameters (optional args).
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

    private static void CheckConstantFalseBranches(SyntaxNode root, List<ArtifactIssue> issues)
    {
        foreach (var node in root.DescendantNodes())
        {
            var condition = node switch
            {
                IfStatementSyntax ifStmt => ifStmt.Condition,
                WhileStatementSyntax whileStmt => whileStmt.Condition,
                _ => null,
            };
            if (condition is null || !IsConstantFalseCondition(condition))
                continue;

            var lineNum = condition.GetLocation().GetLineSpan().StartLinePosition.Line + 1;
            issues.Add(new ArtifactIssue(
                lineNum,
                "ConstantFalseBranch",
                $"Constant-false condition '{condition.ToString().Trim()}' creates dead code and is forbidden in reconstructed source."));
        }
    }

    private static bool IsConstantFalseCondition(ExpressionSyntax expr)
    {
        while (expr is ParenthesizedExpressionSyntax paren)
            expr = paren.Expression;

        if (expr.IsKind(SyntaxKind.FalseLiteralExpression))
            return true;

        if (expr is PrefixUnaryExpressionSyntax { RawKind: (int)SyntaxKind.LogicalNotExpression, Operand: var operand, })
        {
            while (operand is ParenthesizedExpressionSyntax paren)
                operand = paren.Expression;
            return operand.IsKind(SyntaxKind.TrueLiteralExpression);
        }

        return false;
    }

    private static void CheckUnreachableStatements(BlockSyntax block, List<ArtifactIssue> issues)
    {
        var stmts = block.Statements;
        for (var i = 0; i + 1 < stmts.Count; i++)
        {
            if (stmts[i] is not (ReturnStatementSyntax or ThrowStatementSyntax or BreakStatementSyntax or ContinueStatementSyntax))
                continue;

            var next = stmts[i + 1];
            if (next is LabeledStatementSyntax)
                continue;

            var lineNum = next.GetLocation().GetLineSpan().StartLinePosition.Line + 1;
            var snippet = next.ToString().Trim().Split('\n')[0].Trim();
            issues.Add(new ArtifactIssue(
                lineNum,
                "UnreachableStatement",
                $"Statement '{snippet}' is unreachable after unconditional '{stmts[i].ToString().Trim().Split('\n')[0].Trim()}'."));
        }
    }
}
