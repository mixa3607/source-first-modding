using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Sfm.Tools.Services.Reconstruction.Analysis;
using Sfm.Tools.Services.Roslyn;

namespace Sfm.Tools.Services.Reconstruction.Verification;

internal static class CandidateCalleeCollector
{
    public static void Collect(
        SyntaxNode root,
        SemanticModel model,
        string shadowedFullName,
        string strippedFullType,
        HashSet<string> referencedCallees,
        HashSet<string> stringLiterals,
        bool walkAllOverridesAndInterfaces,
        HashSet<(string FullType, string MethodName, int ParamCount)>? calledExternalMethods = null)
    {
        void RecordCalleeKey(IMethodSymbol sym, bool recordExternal)
        {
            var tName = RoslynSymbolHelper.NormalizeShadowedTypeFull(sym.ContainingType, shadowedFullName, strippedFullType);
            var mName = sym.Name;
            if (string.IsNullOrEmpty(tName) || string.IsNullOrEmpty(mName))
                return;

            referencedCallees.Add($"{tName}.{mName}");
            referencedCallees.Add($"{TypeNameHelper.GetShortName(tName)}.{mName}");

            if (recordExternal && calledExternalMethods is not null)
                calledExternalMethods.Add((tName, mName, sym.OriginalDefinition.Parameters.Length));
        }

        bool IsTargetType(IMethodSymbol sym)
        {
            var normalized = RoslynSymbolHelper.NormalizeShadowedTypeFull(sym.ContainingType, shadowedFullName, strippedFullType);
            return string.Equals(normalized, strippedFullType, StringComparison.Ordinal) ||
                   normalized.StartsWith(strippedFullType + ".", StringComparison.Ordinal);
        }

        void AddMethodKey(IMethodSymbol m, bool isBaseCall = false)
        {
            var isTarget = IsTargetType(m);
            RecordCalleeKey(m, recordExternal: !isTarget);

            if (walkAllOverridesAndInterfaces)
            {
                // CIL callvirt targets the declaring base virtual slot or interface slot, while Roslyn binds
                // to the most derived override on the static receiver type.
                for (var ov = m.OverriddenMethod; ov is not null; ov = ov.OverriddenMethod)
                    RecordCalleeKey(ov, recordExternal: false);

                foreach (var ifaceImpl in m.ExplicitInterfaceImplementations)
                    RecordCalleeKey(ifaceImpl, recordExternal: false);
            }
            else if (isBaseCall && !isTarget)
            {
                // For base.Foo() calls, walk the overridden method chain so IL2CPP-inlined base overrides
                // (e.g. Image.OnEnable -> MaskableGraphic.OnEnable -> Graphic.OnEnable) are recognized
                // as called and expanded in pass 2.
                for (var ov = m.OverriddenMethod; ov is not null; ov = ov.OverriddenMethod)
                    RecordCalleeKey(ov, recordExternal: true);
            }
        }

        void AddSymbol(ISymbol sym, bool isBaseCall = false)
        {
            switch (sym)
            {
                case IMethodSymbol m:
                    AddMethodKey(m, isBaseCall);
                    break;
                case IPropertySymbol p:
                    if (p.GetMethod is not null) AddMethodKey(p.GetMethod, isBaseCall);
                    if (p.SetMethod is not null) AddMethodKey(p.SetMethod, isBaseCall);
                    break;
                case IEventSymbol ev:
                    if (ev.AddMethod is not null) AddMethodKey(ev.AddMethod, isBaseCall);
                    if (ev.RemoveMethod is not null) AddMethodKey(ev.RemoveMethod, isBaseCall);
                    break;
            }
        }

        void AddSymbolInfo(SymbolInfo info, bool isBaseCall = false)
        {
            if (info.Symbol is not null)
            {
                AddSymbol(info.Symbol, isBaseCall);
                return;
            }

            // When target class is shadowed, external methods taking the target type fail overload resolution (CS1503)
            // and appear in CandidateSymbols instead of Symbol.
            foreach (var cand in info.CandidateSymbols)
                AddSymbol(cand, isBaseCall);
        }

        foreach (var node in root.DescendantNodes())
        {
            switch (node)
            {
                case InvocationExpressionSyntax inv:
                    var isBaseCall = inv.Expression is MemberAccessExpressionSyntax
                    {
                        Expression: BaseExpressionSyntax,
                    };
                    AddSymbolInfo(model.GetSymbolInfo(inv), isBaseCall);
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
            }
        }

        CSharpFactExtractor.CollectStringLiterals(root, model, stringLiterals);
    }
}
