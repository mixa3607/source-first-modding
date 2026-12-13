using System.Collections.Concurrent;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Sfm.Tools.Services.Roslyn;

namespace Sfm.Tools.Commands.Polish;

internal static class CodeInspector
{
    private static readonly HashSet<string> SkippedGeneratedFiles = new(StringComparer.OrdinalIgnoreCase)
    {
        "SfmReconstructionAttribute.cs",
        "UnitySourceGeneratedAssemblyMonoScriptTypes_v1.cs",
        "Cpp2ILInjected/Cpp2ILHelpers.cs",
        "Properties/AssemblyInfo.cs",
    };

    public static bool IsGeneratedSupportFile(string relativePath) =>
        SkippedGeneratedFiles.Contains(relativePath.Replace('\\', '/'));

    public static InspectResult InspectFile(
        LoadedProject project,
        string targetPath,
        int maxIncoming = 20,
        bool renameObfuscatedPrivateMembers = false)
    {
        var fullTarget = Path.GetFullPath(targetPath);
        if (!project.TreesByFullPath.TryGetValue(fullTarget, out var targetTree))
            throw new FileNotFoundException($"Target file is not part of project '{project.ProjectPath}': {fullTarget}");

        var model = project.Compilation.GetSemanticModel(targetTree);
        var root = targetTree.GetRoot();
        var namedArgIndex = BuildNamedArgumentIndex(project.Compilation);
        var stringLiterals = renameObfuscatedPrivateMembers
            ? BuildStringLiteralIndex(project.Compilation)
            : null;

        var types = new List<string>();
        var topLevelSymbols = new HashSet<INamedTypeSymbol>(SymbolEqualityComparer.Default);
        foreach (var typeDecl in root.DescendantNodes().OfType<BaseTypeDeclarationSyntax>())
        {
            if (model.GetDeclaredSymbol(typeDecl) is { } typeSymbol)
            {
                types.Add(RoslynReferenceLoader.FormatDotFullName(typeSymbol));
                if (typeSymbol.ContainingType is null)
                    topLevelSymbols.Add(typeSymbol.OriginalDefinition);
            }
        }

        var assemblyName = project.Compilation.AssemblyName ?? "the target assembly";
        var symbols = CollectRenameCandidates(
            targetTree,
            root,
            model,
            namedArgIndex,
            assemblyName,
            renameObfuscatedPrivateMembers,
            stringLiterals);
        var commentTargets = CollectCommentTargets(root, model);
        var neighbors = CollectNeighbors(project, targetTree, model, root);
        var incomingNeighbors = CollectIncomingNeighbors(project, targetTree, topLevelSymbols, maxIncoming);

        return new InspectResult
        {
            TargetFile = fullTarget,
            RelativePath = Path.GetRelativePath(project.ProjectDir, fullTarget).Replace('\\', '/'),
            Types = types,
            UninformativeCount = symbols.Count(s => s.IsUninformative && s.RenameAllowed),
            Symbols = symbols,
            CommentTargets = commentTargets,
            Neighbors = neighbors,
            IncomingNeighbors = incomingNeighbors,
        };
    }

    public static ScanResult ScanProject(
        LoadedProject project,
        string? overridesDir,
        int top,
        bool renameObfuscatedPrivateMembers = false)
    {
        var fullOverridesDir = overridesDir is not null ? Path.GetFullPath(overridesDir) : null;
        var stringLiterals = renameObfuscatedPrivateMembers
            ? BuildStringLiteralIndex(project.Compilation)
            : null;
        var entries = new ConcurrentBag<ScanFileEntry>();

        Parallel.ForEach(project.TreesByFullPath, kvp =>
        {
            var fullPath = kvp.Key;
            var tree = kvp.Value;
            var relPath = Path.GetRelativePath(project.ProjectDir, fullPath).Replace('\\', '/');
            if (IsGeneratedSupportFile(relPath))
                return;

            var isOverride = fullOverridesDir is not null &&
                             File.Exists(Path.Combine(fullOverridesDir, relPath.Replace('/', Path.DirectorySeparatorChar)));

            var model = project.Compilation.GetSemanticModel(tree);
            var root = tree.GetRoot();

            var primaryType = root.DescendantNodes()
                .OfType<BaseTypeDeclarationSyntax>()
                .Select(d => model.GetDeclaredSymbol(d))
                .OfType<INamedTypeSymbol>()
                .Select(RoslynReferenceLoader.FormatDotFullName)
                .FirstOrDefault() ?? Path.GetFileNameWithoutExtension(fullPath);

            var uninfLocals = 0;
            var uninfParams = 0;
            var uninfPrivateMembers = 0;
            var samples = new Dictionary<string, int>(StringComparer.Ordinal);

            foreach (var (symbol, _) in EnumerateLocalAndParameterDeclarations(root, model))
            {
                if (symbol.IsImplicitlyDeclared)
                    continue;
                if (!UninformativeNames.IsUninformative(symbol.Name))
                    continue;

                if (symbol is ILocalSymbol)
                    uninfLocals++;
                else if (symbol is IParameterSymbol)
                    uninfParams++;

                samples[symbol.Name] = samples.GetValueOrDefault(symbol.Name) + 1;
            }

            if (renameObfuscatedPrivateMembers && stringLiterals is not null)
            {
                foreach (var (symbol, _) in EnumeratePrivateMemberDeclarations(root, model))
                {
                    if (!UninformativeNames.IsObfuscatedIdentifier(symbol.Name))
                        continue;
                    if (RenameSafetyValidator.GetPrivateMemberRenameDisallowReason(
                            symbol, tree, root, model, stringLiterals) is not null)
                    {
                        continue;
                    }

                    uninfPrivateMembers++;
                    samples[symbol.Name] = samples.GetValueOrDefault(symbol.Name) + 1;
                }
            }

            var total = uninfLocals + uninfParams + uninfPrivateMembers;
            var lineCount = tree.GetText().Lines.Count;

            entries.Add(new ScanFileEntry(
                RelativePath: relPath,
                AbsolutePath: fullPath,
                PrimaryType: primaryType,
                IsOverride: isOverride,
                LineCount: lineCount,
                UninformativeLocals: uninfLocals,
                UninformativeParameters: uninfParams,
                TotalUninformative: total,
                SampleCounts: samples
                    .OrderByDescending(s => s.Value)
                    .ThenBy(s => s.Key, StringComparer.Ordinal)
                    .Take(12)
                    .ToDictionary(s => s.Key, s => s.Value, StringComparer.Ordinal)));
        });

        var all = entries.ToList();
        var sorted = all
            .OrderByDescending(e => e.TotalUninformative)
            .ThenBy(e => e.RelativePath, StringComparer.Ordinal)
            .ToList();

        return new ScanResult
        {
            TotalFiles = all.Count,
            OverrideFiles = all.Count(e => e.IsOverride),
            FilesWithUninformative = all.Count(e => e.TotalUninformative > 0),
            Entries = top > 0 ? sorted.Take(top).ToList() : sorted,
        };
    }

    public static IEnumerable<(ISymbol Symbol, SyntaxToken IdentifierToken)> EnumerateLocalAndParameterDeclarations(
        SyntaxNode root, SemanticModel model)
    {
        foreach (var node in root.DescendantNodes())
        {
            switch (node)
            {
                case VariableDeclaratorSyntax vd:
                    if (model.GetDeclaredSymbol(vd) is ILocalSymbol local)
                        yield return (local, vd.Identifier);
                    break;

                case SingleVariableDesignationSyntax svd:
                    if (model.GetDeclaredSymbol(svd) is ILocalSymbol designLocal)
                        yield return (designLocal, svd.Identifier);
                    break;

                case ForEachStatementSyntax fes:
                    if (model.GetDeclaredSymbol(fes) is { } feLocal)
                        yield return (feLocal, fes.Identifier);
                    break;

                case CatchDeclarationSyntax cd when cd.Identifier.IsKind(SyntaxKind.IdentifierToken):
                    if (model.GetDeclaredSymbol(cd) is { } catchLocal)
                        yield return (catchLocal, cd.Identifier);
                    break;

                case ParameterSyntax ps:
                    if (model.GetDeclaredSymbol(ps) is { } param)
                        yield return (param, ps.Identifier);
                    break;
            }
        }
    }

    public static IEnumerable<(ISymbol Symbol, SyntaxToken IdentifierToken)> EnumeratePrivateMemberDeclarations(
        SyntaxNode root, SemanticModel model)
    {
        foreach (var node in root.DescendantNodes())
        {
            switch (node)
            {
                case FieldDeclarationSyntax fd:
                    foreach (var v in fd.Declaration.Variables)
                    {
                        if (model.GetDeclaredSymbol(v) is IFieldSymbol
                            {
                                DeclaredAccessibility: Accessibility.Private,
                                IsImplicitlyDeclared: false,
                            } field)
                        {
                            yield return (field, v.Identifier);
                        }
                    }

                    break;

                case MethodDeclarationSyntax md:
                    if (model.GetDeclaredSymbol(md) is IMethodSymbol
                        {
                            DeclaredAccessibility: Accessibility.Private,
                            IsImplicitlyDeclared: false,
                            MethodKind: MethodKind.Ordinary,
                        } method)
                    {
                        yield return (method, md.Identifier);
                    }

                    break;
            }
        }
    }

    public static HashSet<string> BuildStringLiteralIndex(CSharpCompilation compilation)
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

    public static string GetSymbolKindName(ISymbol symbol) => symbol switch
    {
        ILocalSymbol => "local",
        IParameterSymbol => "parameter",
        IFieldSymbol => "field",
        IMethodSymbol => "method",
        _ => "unknown",
    };

    public static HashSet<IParameterSymbol> BuildNamedArgumentIndex(CSharpCompilation compilation)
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

                AddParameterAndHierarchy(result, paramSymbol);
            }
        });

        return new HashSet<IParameterSymbol>(result.Keys, SymbolEqualityComparer.Default);
    }

    private static void AddParameterAndHierarchy(
        ConcurrentDictionary<IParameterSymbol, byte> set,
        IParameterSymbol param)
    {
        foreach (var related in EnumerateParameterHierarchy(param))
            set.TryAdd(related, 0);
    }

    public static bool IsParameterBlockedByNamedArgs(
        IParameterSymbol param,
        HashSet<IParameterSymbol> namedArgParams) =>
        EnumerateParameterHierarchy(param).Any(namedArgParams.Contains);

    private static IEnumerable<IParameterSymbol> EnumerateParameterHierarchy(IParameterSymbol param)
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

    public static (string TypeName, string MethodName, string[] ParameterTypes) DescribeOwner(ISymbol symbol)
    {
        if (symbol is IFieldSymbol field)
            return (FormatNestedTypeName(field.ContainingType), "", []);

        if (symbol is IMethodSymbol method)
        {
            var methodParamTypes = method.Parameters
                .Select(p => p.Type.ToDisplayString(SymbolDisplayFormat.MinimallyQualifiedFormat))
                .ToArray();
            return (FormatNestedTypeName(method.ContainingType), method.Name, methodParamTypes);
        }

        var owner = GetEnclosingCallableOrMember(symbol);
        var typeName = FormatNestedTypeName(owner?.ContainingType ?? symbol.ContainingType);

        if (owner is IMethodSymbol m)
        {
            var paramTypes = m.Parameters
                .Select(p => p.Type.ToDisplayString(SymbolDisplayFormat.MinimallyQualifiedFormat))
                .ToArray();
            return (typeName, m.Name, paramTypes);
        }

        if (owner is IPropertySymbol prop)
        {
            var paramTypes = prop.Parameters
                .Select(p => p.Type.ToDisplayString(SymbolDisplayFormat.MinimallyQualifiedFormat))
                .ToArray();
            return (typeName, prop.Name, paramTypes);
        }

        return (typeName, owner?.Name ?? "<unknown>", []);
    }

    public static ISymbol? GetEnclosingCallableOrMember(ISymbol symbol)
    {
        var cur = symbol.ContainingSymbol;
        while (cur is IMethodSymbol { MethodKind: MethodKind.AnonymousFunction or MethodKind.LocalFunction, } inner)
            cur = inner.ContainingSymbol;
        return cur;
    }

    public static string FormatNestedTypeName(INamedTypeSymbol? type)
    {
        if (type is null)
            return "";
        var parts = new Stack<string>();
        for (var cur = type; cur is not null; cur = cur.ContainingType)
            parts.Push(cur.Name);
        return string.Join('.', parts);
    }

    public static bool IsNonPrivateCallable(IMethodSymbol method)
    {
        if (method.MethodKind is MethodKind.AnonymousFunction or MethodKind.LocalFunction)
            return false;
        return method.DeclaredAccessibility != Accessibility.Private;
    }

    private static List<SymbolCandidate> CollectRenameCandidates(
        SyntaxTree targetTree,
        SyntaxNode root,
        SemanticModel model,
        HashSet<IParameterSymbol> namedArgIndex,
        string assemblyName,
        bool renameObfuscatedPrivateMembers,
        HashSet<string>? stringLiterals)
    {
        var list = new List<SymbolCandidate>();
        foreach (var (symbol, token) in EnumerateLocalAndParameterDeclarations(root, model))
        {
            if (symbol.IsImplicitlyDeclared)
                continue;

            var (typeName, methodName, paramTypes) = DescribeOwner(symbol);
            var line = token.GetLocation().GetLineSpan().StartLinePosition.Line + 1;
            var kind = GetSymbolKindName(symbol);
            var symType = symbol switch
            {
                ILocalSymbol l => l.Type.ToDisplayString(SymbolDisplayFormat.MinimallyQualifiedFormat),
                IParameterSymbol p => p.Type.ToDisplayString(SymbolDisplayFormat.MinimallyQualifiedFormat),
                _ => "?",
            };

            string? disallowReason = null;
            if (symbol is IParameterSymbol param)
            {
                disallowReason = RenameSafetyValidator.GetParameterRenameDisallowReason(
                    param,
                    namedArgIndex,
                    forbidNonPrivateParameters: false,
                    assemblyName);
            }

            var allowed = disallowReason is null;

            list.Add(new SymbolCandidate(
                Type: typeName,
                Method: methodName,
                ParameterTypes: paramTypes,
                Kind: kind,
                Name: symbol.Name,
                SymbolType: symType,
                Line: line,
                IsUninformative: UninformativeNames.IsUninformative(symbol.Name),
                RenameAllowed: allowed,
                DisallowReason: disallowReason));
        }

        if (renameObfuscatedPrivateMembers && stringLiterals is not null)
        {
            foreach (var (symbol, token) in EnumeratePrivateMemberDeclarations(root, model))
            {
                if (!UninformativeNames.IsObfuscatedIdentifier(symbol.Name))
                    continue;

                var (typeName, methodName, paramTypes) = DescribeOwner(symbol);
                var line = token.GetLocation().GetLineSpan().StartLinePosition.Line + 1;
                var kind = GetSymbolKindName(symbol);
                var symType = symbol switch
                {
                    IFieldSymbol f => f.Type.ToDisplayString(SymbolDisplayFormat.MinimallyQualifiedFormat),
                    IMethodSymbol m => m.ReturnType.ToDisplayString(SymbolDisplayFormat.MinimallyQualifiedFormat),
                    _ => "?",
                };

                var disallowReason = RenameSafetyValidator.GetPrivateMemberRenameDisallowReason(
                    symbol, targetTree, root, model, stringLiterals);

                list.Add(new SymbolCandidate(
                    Type: typeName,
                    Method: methodName,
                    ParameterTypes: paramTypes,
                    Kind: kind,
                    Name: symbol.Name,
                    SymbolType: symType,
                    Line: line,
                    IsUninformative: true,
                    RenameAllowed: disallowReason is null,
                    DisallowReason: disallowReason));
            }
        }

        return list;
    }

    private static List<MemberSummaryTarget> CollectCommentTargets(SyntaxNode root, SemanticModel model)
    {
        var targets = new List<MemberSummaryTarget>();
        foreach (var node in root.DescendantNodes())
        {
            switch (node)
            {
                case BaseTypeDeclarationSyntax td when model.GetDeclaredSymbol(td) is { } ts:
                    targets.Add(new MemberSummaryTarget(
                        "type",
                        FormatNestedTypeName(ts),
                        ts.Name,
                        null,
                        td.Identifier.GetLocation().GetLineSpan().StartLinePosition.Line + 1,
                        HasXmlDocComment(td)));
                    break;

                case MethodDeclarationSyntax md when model.GetDeclaredSymbol(md) is { } ms:
                    targets.Add(new MemberSummaryTarget(
                        "method",
                        FormatNestedTypeName(ms.ContainingType),
                        ms.Name,
                        ms.Parameters.Select(p => p.Type.ToDisplayString(SymbolDisplayFormat.MinimallyQualifiedFormat)).ToArray(),
                        md.Identifier.GetLocation().GetLineSpan().StartLinePosition.Line + 1,
                        HasXmlDocComment(md)));
                    break;

                case ConstructorDeclarationSyntax cd when model.GetDeclaredSymbol(cd) is { } cs:
                    targets.Add(new MemberSummaryTarget(
                        "method",
                        FormatNestedTypeName(cs.ContainingType),
                        ".ctor",
                        cs.Parameters.Select(p => p.Type.ToDisplayString(SymbolDisplayFormat.MinimallyQualifiedFormat)).ToArray(),
                        cd.Identifier.GetLocation().GetLineSpan().StartLinePosition.Line + 1,
                        HasXmlDocComment(cd)));
                    break;

                case FieldDeclarationSyntax fd:
                    foreach (var v in fd.Declaration.Variables)
                    {
                        if (model.GetDeclaredSymbol(v) is IFieldSymbol fs)
                        {
                            targets.Add(new MemberSummaryTarget(
                                "field",
                                FormatNestedTypeName(fs.ContainingType),
                                fs.Name,
                                null,
                                v.Identifier.GetLocation().GetLineSpan().StartLinePosition.Line + 1,
                                HasXmlDocComment(fd)));
                        }
                    }

                    break;

                case EnumMemberDeclarationSyntax emd when model.GetDeclaredSymbol(emd) is { } ems:
                    targets.Add(new MemberSummaryTarget(
                        "field",
                        FormatNestedTypeName(ems.ContainingType),
                        ems.Name,
                        null,
                        emd.Identifier.GetLocation().GetLineSpan().StartLinePosition.Line + 1,
                        HasXmlDocComment(emd)));
                    break;

                case PropertyDeclarationSyntax pd when model.GetDeclaredSymbol(pd) is { } ps:
                    targets.Add(new MemberSummaryTarget(
                        "property",
                        FormatNestedTypeName(ps.ContainingType),
                        ps.Name,
                        null,
                        pd.Identifier.GetLocation().GetLineSpan().StartLinePosition.Line + 1,
                        HasXmlDocComment(pd)));
                    break;
            }
        }

        return targets;
    }

    private static bool HasXmlDocComment(SyntaxNode node) =>
        node.GetLeadingTrivia().Any(t =>
            t.IsKind(SyntaxKind.SingleLineDocumentationCommentTrivia) ||
            t.IsKind(SyntaxKind.MultiLineDocumentationCommentTrivia));

    private static List<NeighborTypeInfo> CollectNeighbors(
        LoadedProject project,
        SyntaxTree targetTree,
        SemanticModel model,
        SyntaxNode root)
    {
        var assemblySymbol = project.Compilation.Assembly;
        var seen = new Dictionary<string, NeighborTypeInfo>(StringComparer.Ordinal);

        void RecordType(ITypeSymbol? type)
        {
            if (type is null)
                return;

            if (type is IArrayTypeSymbol arr)
            {
                RecordType(arr.ElementType);
                return;
            }

            if (type is not INamedTypeSymbol named)
                return;

            foreach (var arg in named.TypeArguments)
                RecordType(arg);

            var def = named.OriginalDefinition;
            if (!SymbolEqualityComparer.Default.Equals(def.ContainingAssembly, assemblySymbol))
                return;

            var top = def;
            while (top.ContainingType is not null)
                top = top.ContainingType;

            foreach (var loc in top.Locations)
            {
                if (!loc.IsInSource || loc.SourceTree is null || loc.SourceTree == targetTree)
                    continue;

                var fullPath = Path.GetFullPath(loc.SourceTree.FilePath);
                var relPath = Path.GetRelativePath(project.ProjectDir, fullPath).Replace('\\', '/');
                if (IsGeneratedSupportFile(relPath))
                    continue;

                var fullType = RoslynReferenceLoader.FormatDotFullName(top);
                if (!seen.ContainsKey(fullType))
                    seen[fullType] = new NeighborTypeInfo(fullType, relPath, fullPath);
            }
        }

        foreach (var node in root.DescendantNodes())
        {
            if (node is ExpressionSyntax or TypeSyntax)
            {
                var typeInfo = model.GetTypeInfo(node);
                RecordType(typeInfo.Type);
                RecordType(typeInfo.ConvertedType);

                var sym = model.GetSymbolInfo(node).Symbol;
                if (sym is ITypeSymbol ts)
                    RecordType(ts);
                else if (sym?.ContainingType is { } ct)
                    RecordType(ct);
            }
        }

        return seen.Values
            .OrderBy(n => n.FullType, StringComparer.Ordinal)
            .ToList();
    }

    private static List<IncomingNeighborInfo> CollectIncomingNeighbors(
        LoadedProject project,
        SyntaxTree targetTree,
        HashSet<INamedTypeSymbol> targetTopLevelTypes,
        int maxIncoming)
    {
        if (targetTopLevelTypes.Count == 0 || maxIncoming <= 0)
            return [];

        var targetNames = new HashSet<string>(targetTopLevelTypes.Select(t => t.Name), StringComparer.Ordinal);
        var incoming = new ConcurrentBag<IncomingNeighborInfo>();

        Parallel.ForEach(project.TreesByFullPath, kvp =>
        {
            var otherPath = kvp.Key;
            var otherTree = kvp.Value;
            if (otherTree == targetTree)
                return;

            var relPath = Path.GetRelativePath(project.ProjectDir, otherPath).Replace('\\', '/');
            if (IsGeneratedSupportFile(relPath))
                return;

            var otherRoot = otherTree.GetRoot();
            List<SimpleNameSyntax>? matchingIdentifiers = null;
            foreach (var nameNode in otherRoot.DescendantNodes().OfType<SimpleNameSyntax>())
            {
                if (targetNames.Contains(nameNode.Identifier.ValueText))
                    (matchingIdentifiers ??= []).Add(nameNode);
            }

            if (matchingIdentifiers is null)
                return;

            var otherModel = project.Compilation.GetSemanticModel(otherTree);
            var refCount = 0;
            foreach (var nameNode in matchingIdentifiers)
            {
                var sym = otherModel.GetSymbolInfo(nameNode).Symbol;
                if (sym is null)
                    continue;

                var typeSym = sym as INamedTypeSymbol ?? sym.ContainingType;
                while (typeSym?.ContainingType is not null)
                    typeSym = typeSym.ContainingType;

                if (typeSym is not null && targetTopLevelTypes.Contains(typeSym.OriginalDefinition))
                    refCount++;
            }

            if (refCount == 0)
                return;

            var primaryType = otherRoot.DescendantNodes()
                .OfType<BaseTypeDeclarationSyntax>()
                .Select(d => otherModel.GetDeclaredSymbol(d))
                .OfType<INamedTypeSymbol>()
                .Where(t => t.ContainingType is null)
                .Select(RoslynReferenceLoader.FormatDotFullName)
                .FirstOrDefault() ?? Path.GetFileNameWithoutExtension(otherPath);

            incoming.Add(new IncomingNeighborInfo(primaryType, relPath, otherPath, refCount));
        });

        return incoming
            .OrderByDescending(n => n.ReferenceCount)
            .ThenBy(n => n.FullType, StringComparer.Ordinal)
            .Take(maxIncoming)
            .ToList();
    }
}
