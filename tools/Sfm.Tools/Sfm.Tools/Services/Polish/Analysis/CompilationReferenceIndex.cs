using System.Collections.Concurrent;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Sfm.Tools.Services.Polish.Analysis;

public sealed class CompilationReferenceIndex(
    IReadOnlySet<IParameterSymbol> namedArgumentParameters,
    IReadOnlySet<string>? stringLiterals)
{
    public IReadOnlySet<IParameterSymbol> NamedArgumentParameters { get; } = namedArgumentParameters;

    public IReadOnlySet<string>? StringLiterals { get; } = stringLiterals;

    public bool IsParameterBlockedByNamedArgs(IParameterSymbol param) =>
        EnumerateParameterHierarchy(param).Any(NamedArgumentParameters.Contains);

    internal static IEnumerable<IParameterSymbol> EnumerateParameterHierarchy(IParameterSymbol param)
    {
        yield return param;
        yield return param.OriginalDefinition;

        if (param.ContainingSymbol is not IMethodSymbol method)
            yield break;

        var ordinal = param.Ordinal;
        for (var cur = method.OriginalDefinition.OverriddenMethod; cur is not null; cur = cur.OverriddenMethod)
        {
            if (ordinal < cur.Parameters.Length)
                yield return cur.Parameters[ordinal].OriginalDefinition;
        }

        if (method.ContainingType is not { } containingType)
            yield break;

        foreach (var iface in containingType.AllInterfaces)
        {
            foreach (var ifaceMember in iface.GetMembers(method.Name).OfType<IMethodSymbol>())
            {
                var impl = containingType.FindImplementationForInterfaceMember(ifaceMember);
                if (SymbolEqualityComparer.Default.Equals(impl?.OriginalDefinition, method.OriginalDefinition) &&
                    ordinal < ifaceMember.Parameters.Length)
                {
                    yield return ifaceMember.Parameters[ordinal].OriginalDefinition;
                }
            }
        }
    }
}

public interface ICompilationReferenceIndexBuilder
{
    CompilationReferenceIndex Build(
        CSharpCompilation compilation,
        bool includeNamedArguments = true,
        bool includeStringLiterals = false);

    HashSet<string> BuildStringLiteralIndex(CSharpCompilation compilation);
}

internal sealed class CompilationReferenceIndexBuilder : ICompilationReferenceIndexBuilder
{
    public CompilationReferenceIndex Build(
        CSharpCompilation compilation,
        bool includeNamedArguments = true,
        bool includeStringLiterals = false)
    {
        var namedArgs = includeNamedArguments
            ? BuildNamedArgumentIndex(compilation)
            : new HashSet<IParameterSymbol>(SymbolEqualityComparer.Default);
        var stringLiterals = includeStringLiterals
            ? BuildStringLiteralIndex(compilation)
            : null;
        return new CompilationReferenceIndex(namedArgs, stringLiterals);
    }

    public HashSet<string> BuildStringLiteralIndex(CSharpCompilation compilation)
    {
        var result = new ConcurrentDictionary<string, byte>(StringComparer.Ordinal);

        Parallel.ForEach(compilation.SyntaxTrees, tree =>
        {
            var root = tree.GetRoot();
            foreach (var token in root.DescendantTokens())
            {
                if (token.IsKind(SyntaxKind.StringLiteralToken) &&
                    token.ValueText is { Length: > 0 } text)
                {
                    result.TryAdd(text, 0);
                }
            }
        });

        return new HashSet<string>(result.Keys, StringComparer.Ordinal);
    }

    private static HashSet<IParameterSymbol> BuildNamedArgumentIndex(CSharpCompilation compilation)
    {
        var result = new ConcurrentDictionary<IParameterSymbol, byte>(SymbolEqualityComparer.Default);

        Parallel.ForEach(compilation.SyntaxTrees, tree =>
        {
            var root = tree.GetRoot();
            List<ArgumentSyntax>? namedArgs = null;
            foreach (var arg in root.DescendantNodes().OfType<ArgumentSyntax>())
            {
                if (arg.NameColon is not null)
                    (namedArgs ??= []).Add(arg);
            }

            if (namedArgs is null)
                return;

            var model = compilation.GetSemanticModel(tree);
            foreach (var arg in namedArgs)
            {
                if (model.GetSymbolInfo(arg.NameColon!.Name).Symbol is not IParameterSymbol paramSymbol)
                    continue;

                foreach (var related in CompilationReferenceIndex.EnumerateParameterHierarchy(paramSymbol))
                    result.TryAdd(related, 0);
            }
        });

        return new HashSet<IParameterSymbol>(result.Keys, SymbolEqualityComparer.Default);
    }
}
