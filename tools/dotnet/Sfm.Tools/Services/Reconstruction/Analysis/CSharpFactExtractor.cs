using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Operations;
using Sfm.Tools.Services.Roslyn;

namespace Sfm.Tools.Services.Reconstruction.Analysis;

public sealed class CSharpFactsBag
{
    public HashSet<(string TypeFull, string FieldLogical)> FieldReads { get; } = [];
    public HashSet<(string TypeFull, string FieldLogical)> FieldWrites { get; } = [];
    public HashSet<double> FloatValues { get; } = [];
    public HashSet<long> IntValues { get; } = [];
    public HashSet<IMethodSymbol> CalledOwnMethods { get; } = new(SymbolEqualityComparer.Default);
    public HashSet<(string FullType, string MethodName, int ParamCount)> CalledExternalMethods { get; } = [];
    public int CatchCount { get; set; }

    public void AddFloat(float f) => FloatValues.Add(f);

    public void AddInt(long v, ITypeSymbol? targetType)
    {
        IntValues.Add(v);
        if (targetType?.SpecialType is SpecialType.System_Single or SpecialType.System_Double)
            FloatValues.Add(v);
    }

    public void MergeFrom(CSharpFactsBag src)
    {
        FieldReads.UnionWith(src.FieldReads);
        FieldWrites.UnionWith(src.FieldWrites);
        FloatValues.UnionWith(src.FloatValues);
        IntValues.UnionWith(src.IntValues);
        CalledOwnMethods.UnionWith(src.CalledOwnMethods);
        CalledExternalMethods.UnionWith(src.CalledExternalMethods);
        CatchCount += src.CatchCount;
    }
}

public static class CSharpFactExtractor
{
    public static void CollectFromNode(
        SyntaxNode rootNode,
        SemanticModel model,
        CSharpCompilation compilation,
        CSharpFactsBag target,
        HashSet<(string FullType, string MethodName, int ParamCount)>? classExternalMethods,
        bool includeUnityKnownConstants = true)
    {
        var opRoots = new List<IOperation>();
        foreach (var desc in rootNode.DescendantNodesAndSelf())
        {
            switch (desc)
            {
                case BaseMethodDeclarationSyntax m when m.Body is not null:
                    if (model.GetOperation(m.Body) is { } mb) opRoots.Add(mb);
                    if (m is ConstructorDeclarationSyntax ctor && ctor.Initializer is not null &&
                        model.GetOperation(ctor.Initializer) is { } ci)
                        opRoots.Add(ci);
                    break;
                case BaseMethodDeclarationSyntax m when m.ExpressionBody is not null:
                    if (model.GetOperation(m.ExpressionBody) is { } meb) opRoots.Add(meb);
                    if (m is ConstructorDeclarationSyntax ctorExpr && ctorExpr.Initializer is not null &&
                        model.GetOperation(ctorExpr.Initializer) is { } cie)
                        opRoots.Add(cie);
                    break;
                case AccessorDeclarationSyntax acc when acc.Body is not null:
                    if (model.GetOperation(acc.Body) is { } ab) opRoots.Add(ab);
                    break;
                case AccessorDeclarationSyntax acc when acc.ExpressionBody is not null:
                    if (model.GetOperation(acc.ExpressionBody) is { } aeb) opRoots.Add(aeb);
                    break;
                case ArrowExpressionClauseSyntax arrow when arrow.Parent is PropertyDeclarationSyntax or IndexerDeclarationSyntax:
                    if (model.GetOperation(arrow) is { } pa) opRoots.Add(pa);
                    break;
                case EqualsValueClauseSyntax eq when IsTopLevelInitializer(eq):
                    if (model.GetOperation(eq) is { } eqOp) opRoots.Add(eqOp);
                    break;
            }
        }

        if (rootNode is EqualsValueClauseSyntax or BlockSyntax or ArrowExpressionClauseSyntax)
        {
            if (model.GetOperation(rootNode) is { } rootOp && !opRoots.Contains(rootOp))
                opRoots.Add(rootOp);
        }

        foreach (var opRoot in opRoots)
        {
            foreach (var op in opRoot.DescendantsAndSelf())
                ProcessOperation(op, model, compilation, target, classExternalMethods, includeUnityKnownConstants);
        }

        foreach (var fieldDecl in rootNode.DescendantNodesAndSelf().OfType<FieldDeclarationSyntax>())
        {
            if (!fieldDecl.Modifiers.Any(SyntaxKind.ConstKeyword))
                continue;
            foreach (var v in fieldDecl.Declaration.Variables)
            {
                if (model.GetDeclaredSymbol(v) is IFieldSymbol { HasConstantValue: true, } fs)
                    RecordConstantValue(fs.ConstantValue, fs.Type, target);
            }
        }

        target.CatchCount += rootNode.DescendantNodesAndSelf().OfType<CatchClauseSyntax>().Count();
    }

    public static void CollectStringLiterals(SyntaxNode root, SemanticModel model, HashSet<string> stringLiterals)
    {
        foreach (var node in root.DescendantNodes())
        {
            switch (node)
            {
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

    private static bool IsTopLevelInitializer(EqualsValueClauseSyntax eq) => eq.Parent switch
    {
        PropertyDeclarationSyntax or ParameterSyntax => true,
        VariableDeclaratorSyntax { Parent.Parent: BaseFieldDeclarationSyntax, } => true,
        _ => false,
    };

    private static void ProcessOperation(
        IOperation op,
        SemanticModel model,
        CSharpCompilation compilation,
        CSharpFactsBag target,
        HashSet<(string FullType, string MethodName, int ParamCount)>? classExternalMethods,
        bool includeUnityKnownConstants)
    {
        if (op.ConstantValue.HasValue && op.ConstantValue.Value is not null)
            RecordConstantValue(op.ConstantValue.Value, op.Type, target);

        if (op is IConversionOperation conv &&
            conv.Operand.ConstantValue.HasValue &&
            conv.Operand.ConstantValue.Value is not null &&
            conv.Type is not null)
        {
            RecordConstantValue(conv.Operand.ConstantValue.Value, conv.Type, target);
        }

        switch (op)
        {
            case IFieldInitializerOperation fi:
                foreach (var f in fi.InitializedFields)
                {
                    if (f.IsConst) continue;
                    var tFull = RoslynSymbolHelper.FormatDotFullName(f.ContainingType);
                    target.FieldWrites.Add((tFull, f.Name));
                }

                break;

            case IPropertyInitializerOperation pi:
                foreach (var p in pi.InitializedProperties)
                {
                    var tFull = RoslynSymbolHelper.FormatDotFullName(p.ContainingType);
                    target.FieldWrites.Add((tFull, p.Name));
                }

                break;

            case IFieldReferenceOperation fr:
                if (!fr.Field.IsConst)
                {
                    var tFull = RoslynSymbolHelper.FormatDotFullName(fr.Field.ContainingType);
                    var logicalName = fr.Field.IsImplicitlyDeclared && fr.Field.AssociatedSymbol is IPropertySymbol assocProp
                        ? assocProp.Name
                        : fr.Field.Name;
                    var (isRead, isWrite) = ClassifyMemberUsage(fr, fr.Field.Type.IsValueType);
                    if (isRead) target.FieldReads.Add((tFull, logicalName));
                    if (isWrite) target.FieldWrites.Add((tFull, logicalName));
                }

                break;

            case IPropertyReferenceOperation pr:
            {
                var prop = pr.Property;
                var tFull = RoslynSymbolHelper.FormatDotFullName(prop.ContainingType);
                var (isRead, isWrite) = ClassifyMemberUsage(pr, prop.Type.IsValueType);
                if (isRead) target.FieldReads.Add((tFull, prop.Name));
                if (isWrite) target.FieldWrites.Add((tFull, prop.Name));

                if (isRead && prop.GetMethod is { } gm)
                    RecordMethodCall(gm, compilation, target, classExternalMethods);
                if (isWrite && prop.SetMethod is { } sm)
                    RecordMethodCall(sm, compilation, target, classExternalMethods);

                if (includeUnityKnownConstants)
                    UnityKnownConstants.RecordPropertyConstants(tFull, prop.Name, target);
                break;
            }

            case IEventReferenceOperation er:
            {
                var tFull = RoslynSymbolHelper.FormatDotFullName(er.Event.ContainingType);
                var (isRead, isWrite) = ClassifyMemberUsage(er, isValueType: false);
                if (isRead || er.Parent is IEventAssignmentOperation)
                    target.FieldReads.Add((tFull, er.Event.Name));
                if (isWrite || er.Parent is IEventAssignmentOperation)
                    target.FieldWrites.Add((tFull, er.Event.Name));
                break;
            }

            case IEventAssignmentOperation ea:
                if (ea.EventReference is IEventReferenceOperation evRef)
                {
                    var tFull = RoslynSymbolHelper.FormatDotFullName(evRef.Event.ContainingType);
                    target.FieldReads.Add((tFull, evRef.Event.Name));
                    target.FieldWrites.Add((tFull, evRef.Event.Name));
                    if (ea.Adds && evRef.Event.AddMethod is { } am)
                        RecordMethodCall(am, compilation, target, classExternalMethods);
                    if (!ea.Adds && evRef.Event.RemoveMethod is { } rm)
                        RecordMethodCall(rm, compilation, target, classExternalMethods);
                }

                break;

            case IInvocationOperation inv:
                RecordMethodCall(inv.TargetMethod, compilation, target, classExternalMethods);
                if (includeUnityKnownConstants)
                    UnityKnownConstants.RecordCallConstants(inv, target);
                break;

            case IBinaryOperation bin when bin.OperatorMethod is { } binOpMethod:
                RecordMethodCall(binOpMethod, compilation, target, classExternalMethods);
                if (includeUnityKnownConstants)
                    UnityKnownConstants.RecordMethodConstants(binOpMethod, target);
                break;

            case IUnaryOperation un when un.OperatorMethod is { } unOpMethod:
                RecordMethodCall(unOpMethod, compilation, target, classExternalMethods);
                if (includeUnityKnownConstants)
                    UnityKnownConstants.RecordMethodConstants(unOpMethod, target);
                break;

            case IObjectCreationOperation objCreate:
                if (objCreate.Constructor is { } ctor)
                {
                    RecordMethodCall(ctor, compilation, target, classExternalMethods);
                    if (includeUnityKnownConstants)
                        UnityKnownConstants.RecordCtorConstants(ctor, target);
                }

                break;

            case IMethodReferenceOperation mref:
                RecordMethodCall(mref.Method, compilation, target, classExternalMethods);
                break;

            case IAwaitOperation awaitOp when awaitOp.Syntax is AwaitExpressionSyntax awaitSyntax:
                foreach (var awaitMethod in EnumerateAwaitMethods(model, awaitSyntax))
                    RecordMethodCall(awaitMethod, compilation, target, classExternalMethods);
                break;
        }
    }

    internal static IEnumerable<IMethodSymbol> EnumerateAwaitMethods(
        SemanticModel model,
        AwaitExpressionSyntax awaitExpr)
    {
        var info = model.GetAwaitExpressionInfo(awaitExpr);
        if (info.GetAwaiterMethod is not null)
            yield return info.GetAwaiterMethod.ReducedFrom ?? info.GetAwaiterMethod;
        if (info.IsCompletedProperty is { GetMethod: { } isCompletedGetter, })
            yield return isCompletedGetter;
        if (info.GetResultMethod is not null)
            yield return info.GetResultMethod;

        var awaiterType = info.GetAwaiterMethod?.ReturnType;
        if (awaiterType is null)
            yield break;

        for (var current = awaiterType; current is not null; current = current.BaseType)
        {
            foreach (var member in current.GetMembers())
            {
                if (member is IMethodSymbol { MethodKind: MethodKind.Ordinary or MethodKind.ExplicitInterfaceImplementation, Parameters.Length: 1, } method &&
                    IsAwaiterCompletionMethod(method))
                {
                    yield return method;
                }
            }
        }
    }

    private static bool IsAwaiterCompletionMethod(IMethodSymbol method) =>
        method.Name is "OnCompleted" or "UnsafeOnCompleted" ||
        method.ExplicitInterfaceImplementations.Any(static i => i.Name is "OnCompleted" or "UnsafeOnCompleted");

    private static void RecordMethodCall(
        IMethodSymbol m,
        CSharpCompilation compilation,
        CSharpFactsBag target,
        HashSet<(string FullType, string MethodName, int ParamCount)>? classExternalMethods)
    {
        if (SymbolEqualityComparer.Default.Equals(m.ContainingModule, compilation.SourceModule))
        {
            target.CalledOwnMethods.Add(m.OriginalDefinition);
            return;
        }

        if (m.ContainingType is null)
            return;

        var tFull = RoslynSymbolHelper.FormatDotFullName(m.ContainingType);
        if (!string.IsNullOrEmpty(tFull) && !string.IsNullOrEmpty(m.Name))
        {
            var entry = (tFull, m.Name, m.OriginalDefinition.Parameters.Length);
            target.CalledExternalMethods.Add(entry);
            classExternalMethods?.Add(entry);
        }
    }

    private static (bool IsRead, bool IsWrite) ClassifyMemberUsage(IMemberReferenceOperation memberOp, bool isValueType)
    {
        var cur = (IOperation)memberOp;
        var parent = cur.Parent;

        if (isValueType)
        {
            while (parent is IMemberReferenceOperation parentMem && ReferenceEquals(parentMem.Instance, cur))
            {
                cur = parentMem;
                parent = cur.Parent;
            }
        }

        if (parent is ISimpleAssignmentOperation simple && ReferenceEquals(simple.Target, cur))
            return (IsRead: !ReferenceEquals(cur, memberOp), IsWrite: true);

        if (parent is ICompoundAssignmentOperation compound && ReferenceEquals(compound.Target, cur))
            return (true, true);

        if (parent is IIncrementOrDecrementOperation incDec && ReferenceEquals(incDec.Target, cur))
            return (true, true);

        if (parent is ITupleOperation && parent.Parent is IDeconstructionAssignmentOperation deconst &&
            ReferenceEquals(deconst.Target, parent))
            return (false, true);

        if (parent is IArgumentOperation arg && arg.Parameter is not null)
        {
            return arg.Parameter.RefKind switch
            {
                RefKind.Out => (false, true),
                RefKind.Ref => (true, true),
                _ => (true, false),
            };
        }

        if (isValueType && parent is IInvocationOperation inv && ReferenceEquals(inv.Instance, cur))
            return (true, true);

        if (isValueType && parent is IPropertyReferenceOperation idxProp && ReferenceEquals(idxProp.Instance, cur))
        {
            var (_, w) = ClassifyMemberUsage(idxProp, idxProp.Type?.IsValueType ?? false);
            if (w) return (true, true);
        }

        return (true, false);
    }

    private static void RecordConstantValue(object? val, ITypeSymbol? targetType, CSharpFactsBag target)
    {
        switch (val)
        {
            case float f when float.IsFinite(f):
                target.AddFloat(f);
                break;
            case double d when double.IsFinite(d):
                target.FloatValues.Add(d);
                break;
            case sbyte v:
                target.AddInt(v, targetType);
                break;
            case byte v:
                target.AddInt(v, targetType);
                break;
            case short v:
                target.AddInt(v, targetType);
                break;
            case ushort v:
                target.AddInt(v, targetType);
                break;
            case char v:
                target.AddInt(v, targetType);
                break;
            case int v:
                target.AddInt(v, targetType);
                break;
            case uint v:
                target.AddInt(v, targetType);
                target.AddInt(unchecked((int)v), targetType);
                break;
            case long v:
                target.AddInt(v, targetType);
                break;
            case ulong v:
                target.AddInt(unchecked((long)v), targetType);
                break;
        }
    }
}
