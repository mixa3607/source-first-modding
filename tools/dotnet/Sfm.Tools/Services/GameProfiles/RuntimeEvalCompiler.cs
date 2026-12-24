using System.Reflection.PortableExecutable;
using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Emit;
using Microsoft.Extensions.Logging;
using Sfm.Common.Services.Config;
using Sfm.Tools.Services.Roslyn;

namespace Sfm.Tools.Services.GameProfiles;

internal sealed class RuntimeEvalCompiler(
    RepoConfigService configService,
    ILogger<RuntimeEvalCompiler> logger)
{
    private const string GeneratedEntryTypeName = "SfmRuntimeEvalEntry";
    private const string GeneratedEntryMethodName = "Run";

    private static readonly SyntaxAnnotation LastExprAnnotation = new("SfmLastUserExpr");
    private static readonly SyntaxAnnotation TrailingNullReturnAnnotation = new("SfmTrailingNullReturn");
    private const string OrigLineAnnotationKind = "SfmOrigLine";

    private static readonly string[] OfflineGeneratorPrefixes =
    [
        "AsmResolver",
        "AssetRipper.",
        "Cpp2IL",
        "Disarm",
        "Gee.External.Capstone",
        "Iced",
        "Il2CppInterop.Generator",
        "LibCpp2IL",
        "StableNameDotNet",
        "WasmDisassembler",
    ];

    private readonly RepoConfigService _configService = configService;
    private readonly ILogger<RuntimeEvalCompiler> _logger = logger;

    public RuntimeEvalCompileResult CompileFile(string scriptFilePath, string? startPath = null)
    {
        var fullScriptPath = Path.GetFullPath(scriptFilePath);
        if (!File.Exists(fullScriptPath))
            throw new FileNotFoundException($"C# script file not found: {fullScriptPath}", fullScriptPath);

        var anchorPath = string.IsNullOrWhiteSpace(startPath)
            ? Directory.GetCurrentDirectory()
            : Path.GetFullPath(startPath);
        var repoRootPath = _configService.FindRepoRoot(anchorPath);
        var config = _configService.Load(repoRootPath);

        var backend = config.TryBind<string>("game.scriptingBackend", out var rawBackend) &&
                      !string.IsNullOrWhiteSpace(rawBackend)
            ? rawBackend.Trim().ToLowerInvariant()
            : throw new ConfigQueryException("Configuration key 'game.scriptingBackend' must not be empty.");

        var managedDir = config.TryBind<string>("datasets.managedDir", out var rawManagedDir) &&
                         !string.IsNullOrWhiteSpace(rawManagedDir)
            ? config.ResolvePath(rawManagedDir)
            : string.Empty;

        var references = LoadRuntimeReferences(repoRootPath, backend, managedDir, out var loadedAssemblies);
        _logger.LogInformation(
            "Compiling runtime C# script ({Backend}, {RefCount} references): {ScriptPath}",
            backend,
            references.Count,
            fullScriptPath);

        var sourceText = File.ReadAllText(fullScriptPath, Encoding.UTF8);
        return CompileSource(sourceText, fullScriptPath, backend, references, loadedAssemblies);
    }

    internal static RuntimeEvalCompileResult CompileSource(
        string sourceText,
        string fullScriptPath,
        string backend,
        IReadOnlyList<MetadataReference> references,
        IReadOnlySet<string> loadedAssemblies)
    {
        var preprocessorSymbols = string.Equals(backend, "mono", StringComparison.OrdinalIgnoreCase)
            ? new[] { "SFM_MONO" }
            : new[] { "SFM_IL2CPP" };
        var parseOptions = new CSharpParseOptions(LanguageVersion.Preview, preprocessorSymbols: preprocessorSymbols);
        var originalTree = CSharpSyntaxTree.ParseText(sourceText, parseOptions, path: fullScriptPath, encoding: Encoding.UTF8);
        var root = originalTree.GetCompilationUnitRoot();

        var assemblyName = $"Sfm.RuntimeEval.{Guid.NewGuid():N}";
        var compilationOptions = new CSharpCompilationOptions(
            OutputKind.DynamicallyLinkedLibrary,
            optimizationLevel: OptimizationLevel.Release,
            allowUnsafe: true,
            nullableContextOptions: NullableContextOptions.Disable,
            specificDiagnosticOptions:
            [
                new KeyValuePair<string, ReportDiagnostic>("CS0162", ReportDiagnostic.Suppress),
                new KeyValuePair<string, ReportDiagnostic>("CS1701", ReportDiagnostic.Suppress),
                new KeyValuePair<string, ReportDiagnostic>("CS1702", ReportDiagnostic.Suppress),
            ]);

        string entryType;
        string entryMethod;
        CSharpCompilation compilation;

        if (TryFindExplicitEntryPoint(root, out var explicitType, out var explicitMethod))
        {
            entryType = explicitType;
            entryMethod = explicitMethod;
            compilation = CSharpCompilation.Create(assemblyName, [originalTree], references, compilationOptions);
        }
        else
        {
            entryType = GeneratedEntryTypeName;
            entryMethod = GeneratedEntryMethodName;
            var wrappedTree = BuildWrappedSyntaxTree(root, fullScriptPath, parseOptions, loadedAssemblies);
            compilation = CSharpCompilation.Create(assemblyName, [wrappedTree], references, compilationOptions);
            compilation = PromoteTailExpressionReturn(compilation, wrappedTree);
        }

        using var peStream = new MemoryStream();
        using var pdbStream = new MemoryStream();
        var emitResult = compilation.Emit(
            peStream,
            pdbStream,
            options: new EmitOptions(debugInformationFormat: DebugInformationFormat.PortablePdb));

        var errors = emitResult.Diagnostics
            .Where(d => d.Severity == DiagnosticSeverity.Error)
            .Select(FormatDiagnostic)
            .ToList();

        if (!emitResult.Success)
        {
            return new RuntimeEvalCompileResult(
                Ok: false,
                AssemblyName: null,
                EntryType: null,
                EntryMethod: null,
                AssemblyBase64: null,
                PdbBase64: null,
                Diagnostics: errors);
        }

        return new RuntimeEvalCompileResult(
            Ok: true,
            AssemblyName: assemblyName,
            EntryType: entryType,
            EntryMethod: entryMethod,
            AssemblyBase64: Convert.ToBase64String(peStream.ToArray()),
            PdbBase64: Convert.ToBase64String(pdbStream.ToArray()),
            Diagnostics: []);
    }

    private static List<MetadataReference> LoadRuntimeReferences(
        string repoRootPath,
        string backend,
        string managedDir,
        out HashSet<string> loadedAssemblies)
    {
        var references = new List<MetadataReference>();
        loadedAssemblies = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        if (string.Equals(backend, "mono", StringComparison.OrdinalIgnoreCase))
        {
            if (string.IsNullOrWhiteSpace(managedDir))
                throw new ConfigQueryException("Configuration key 'datasets.managedDir' must not be empty for Mono runtime compilation.");

            if (!Directory.Exists(managedDir))
                throw new DirectoryNotFoundException($"Mono Managed directory not found: {managedDir}");

            AddManagedDlls(managedDir, references, loadedAssemblies);
            var monoCoreDir = ResolveBepInExCoreDirectory(repoRootPath);
            AddManagedDlls(monoCoreDir, references, loadedAssemblies, stem => !IsOfflineGeneratorAssembly(stem));
        }
        else if (string.Equals(backend, "il2cpp", StringComparison.OrdinalIgnoreCase))
        {
            var bclDir = Path.Combine(repoRootPath, "mods", "BepInEx--BepInEx", "output", "payload", "dotnet");
            if (Directory.Exists(bclDir))
            {
                AddManagedDlls(bclDir, references, loadedAssemblies);
            }
            else
            {
                foreach (var bclPath in RoslynReferenceLoader.ResolveBclReferenceAssemblies())
                {
                    var full = Path.GetFullPath(bclPath);
                    if (loadedAssemblies.Add(Path.GetFileNameWithoutExtension(full)))
                        references.Add(MetadataReference.CreateFromFile(full));
                }
            }

            var il2CppCoreDir = ResolveBepInExCoreDirectory(repoRootPath);
            AddManagedDlls(il2CppCoreDir, references, loadedAssemblies, stem => !IsOfflineGeneratorAssembly(stem));

            var interopDir = Path.Combine(repoRootPath, "extracted", "bepinex-libs", "output", "interop");
            if (!Directory.Exists(interopDir))
                throw new DirectoryNotFoundException($"IL2CPP interop directory not found: {interopDir}");

            AddManagedDlls(interopDir, references, loadedAssemblies);
        }
        else
        {
            throw new ConfigQueryException($"Unsupported game.scriptingBackend '{backend}' (expected 'il2cpp' or 'mono').");
        }

        var sfmModsSrc = Path.Combine(repoRootPath, "mods", "mixa3607--SfmMods", "src");
        if (Directory.Exists(sfmModsSrc))
        {
            var pluginDlls = Directory.EnumerateFiles(sfmModsSrc, "*.dll", SearchOption.AllDirectories)
                .Where(p => p.Replace('\\', '/').Contains("/bin/publish/BepInEx/plugins/", StringComparison.OrdinalIgnoreCase))
                .OrderBy(p => p, StringComparer.OrdinalIgnoreCase);

            foreach (var dllPath in pluginDlls)
                TryAddMetadataReference(dllPath, references, loadedAssemblies);
        }

        return references;
    }

    private static string ResolveBepInExCoreDirectory(string repoRootPath)
    {
        var extractedCore = Path.Combine(repoRootPath, "extracted", "bepinex-libs", "output", "core");
        if (Directory.Exists(extractedCore))
            return extractedCore;

        var payloadCore = Path.Combine(repoRootPath, "mods", "BepInEx--BepInEx", "output", "payload", "BepInEx", "core");
        if (Directory.Exists(payloadCore))
            return payloadCore;

        throw new DirectoryNotFoundException(
            $"BepInEx core directory not found at '{extractedCore}' or '{payloadCore}'.");
    }

    private static void AddManagedDlls(
        string directory,
        List<MetadataReference> references,
        HashSet<string> loadedAssemblies,
        Func<string, bool>? includeStem = null)
    {
        foreach (var dllPath in Directory.EnumerateFiles(directory, "*.dll")
                     .OrderBy(Path.GetFileName, StringComparer.OrdinalIgnoreCase))
        {
            var stem = Path.GetFileNameWithoutExtension(dllPath);
            if (includeStem is not null && !includeStem(stem))
                continue;

            TryAddMetadataReference(dllPath, references, loadedAssemblies);
        }
    }

    private static void TryAddMetadataReference(
        string dllPath,
        List<MetadataReference> references,
        HashSet<string> loadedAssemblies)
    {
        var stem = Path.GetFileNameWithoutExtension(dllPath);
        if (loadedAssemblies.Contains(stem))
            return;

        try
        {
            using var stream = File.OpenRead(dllPath);
            using var peReader = new PEReader(stream);
            if (!peReader.HasMetadata)
                return;
        }
        catch (BadImageFormatException)
        {
            return;
        }

        loadedAssemblies.Add(stem);
        references.Add(MetadataReference.CreateFromFile(dllPath));
    }

    private static bool IsOfflineGeneratorAssembly(string stem) =>
        OfflineGeneratorPrefixes.Any(prefix => stem.StartsWith(prefix, StringComparison.OrdinalIgnoreCase));

    private static bool TryFindExplicitEntryPoint(
        CompilationUnitSyntax root,
        out string entryType,
        out string entryMethod)
    {
        entryType = string.Empty;
        entryMethod = string.Empty;

        if (root.Members.Count == 0 || root.Members.OfType<GlobalStatementSyntax>().Any())
            return false;

        var candidates = new List<string>();
        foreach (var member in root.Members)
            CollectCandidateEntryClasses(member, currentNamespace: null, candidates);

        if (candidates.Count == 0)
            return false;

        var preferred = candidates.FirstOrDefault(c =>
                            c.EndsWith($".{GeneratedEntryTypeName}", StringComparison.Ordinal) ||
                            string.Equals(c, GeneratedEntryTypeName, StringComparison.Ordinal))
                        ?? candidates.FirstOrDefault(c =>
                            c.EndsWith(".Script", StringComparison.Ordinal) ||
                            string.Equals(c, "Script", StringComparison.Ordinal))
                        ?? (candidates.Count == 1 ? candidates[0] : null);

        if (preferred is null)
            return false;

        entryType = preferred;
        entryMethod = GeneratedEntryMethodName;
        return true;
    }

    private static void CollectCandidateEntryClasses(
        MemberDeclarationSyntax member,
        string? currentNamespace,
        List<string> candidates)
    {
        switch (member)
        {
            case BaseNamespaceDeclarationSyntax ns:
            {
                var nsName = string.IsNullOrEmpty(currentNamespace)
                    ? ns.Name.ToString()
                    : $"{currentNamespace}.{ns.Name}";
                foreach (var child in ns.Members)
                    CollectCandidateEntryClasses(child, nsName, candidates);
                break;
            }
            case ClassDeclarationSyntax cls when cls.TypeParameterList is null:
            {
                var hasRun = cls.Members
                    .OfType<MethodDeclarationSyntax>()
                    .Any(m => string.Equals(m.Identifier.ValueText, GeneratedEntryMethodName, StringComparison.Ordinal) &&
                              m.ParameterList.Parameters.Count == 0 &&
                              m.TypeParameterList is null &&
                              m.Modifiers.Any(SyntaxKind.PublicKeyword) &&
                              m.Modifiers.Any(SyntaxKind.StaticKeyword));
                if (hasRun)
                {
                    var fullName = string.IsNullOrEmpty(currentNamespace)
                        ? cls.Identifier.ValueText
                        : $"{currentNamespace}.{cls.Identifier.ValueText}";
                    candidates.Add(fullName);
                }

                break;
            }
        }
    }

    private static SyntaxTree BuildWrappedSyntaxTree(
        CompilationUnitSyntax root,
        string fullScriptPath,
        CSharpParseOptions parseOptions,
        IReadOnlySet<string> loadedAssemblies)
    {
        var usings = BuildDefaultUsings(root.Usings, loadedAssemblies);
        var rewriter = new VoidReturnRewriter();

        var statements = new List<StatementSyntax>();
        foreach (var global in root.Members.OfType<GlobalStatementSyntax>())
        {
            var line = global.GetLocation().GetLineSpan().StartLinePosition.Line + 1;
            var rewritten = (StatementSyntax)rewriter.Visit(global.Statement);
            statements.Add(rewritten.WithAdditionalAnnotations(new SyntaxAnnotation(OrigLineAnnotationKind, line.ToString())));
        }

        if (statements.Count > 0 && statements[^1] is ExpressionStatementSyntax lastExpr)
        {
            var fixedExpr = lastExpr.SemicolonToken.IsMissing
                ? lastExpr.WithSemicolonToken(SyntaxFactory.Token(SyntaxKind.SemicolonToken))
                : lastExpr;
            statements[^1] = fixedExpr.WithAdditionalAnnotations(LastExprAnnotation);
        }

        var needsTrailingReturn = statements.Count == 0 ||
                                  statements[^1] is not (ReturnStatementSyntax or ThrowStatementSyntax);
        if (needsTrailingReturn)
        {
            var nullReturn = SyntaxFactory.ReturnStatement(
                    SyntaxFactory.LiteralExpression(SyntaxKind.NullLiteralExpression))
                .WithAdditionalAnnotations(TrailingNullReturnAnnotation);
            statements.Add(nullReturn);
        }

        var runMethod = SyntaxFactory.MethodDeclaration(
                SyntaxFactory.NullableType(SyntaxFactory.PredefinedType(SyntaxFactory.Token(SyntaxKind.ObjectKeyword))),
                SyntaxFactory.Identifier(GeneratedEntryMethodName))
            .WithModifiers(SyntaxFactory.TokenList(
                SyntaxFactory.Token(SyntaxKind.PublicKeyword),
                SyntaxFactory.Token(SyntaxKind.StaticKeyword)))
            .WithBody(SyntaxFactory.Block(statements));

        var peerMembers = new List<MemberDeclarationSyntax>();
        foreach (var member in root.Members.Where(m => m is not GlobalStatementSyntax))
        {
            var line = member.GetLocation().GetLineSpan().StartLinePosition.Line + 1;
            peerMembers.Add(member.WithAdditionalAnnotations(new SyntaxAnnotation(OrigLineAnnotationKind, line.ToString())));
        }

        var entryClass = SyntaxFactory.ClassDeclaration(GeneratedEntryTypeName)
            .WithModifiers(SyntaxFactory.TokenList(
                SyntaxFactory.Token(SyntaxKind.PublicKeyword),
                SyntaxFactory.Token(SyntaxKind.StaticKeyword)))
            .WithMembers(SyntaxFactory.List<MemberDeclarationSyntax>([runMethod]));

        var allMembers = new List<MemberDeclarationSyntax>(1 + peerMembers.Count) { entryClass };
        allMembers.AddRange(peerMembers);

        var unit = SyntaxFactory.CompilationUnit()
            .WithUsings(SyntaxFactory.List(usings))
            .WithMembers(SyntaxFactory.List(allMembers))
            .NormalizeWhitespace();

        unit = unit.ReplaceNodes(
            unit.GetAnnotatedNodes(OrigLineAnnotationKind),
            (orig, current) =>
            {
                var ann = orig.GetAnnotations(OrigLineAnnotationKind).First();
                return AttachLineDirective(current, int.Parse(ann.Data!, System.Globalization.CultureInfo.InvariantCulture), fullScriptPath);
            });

        return CSharpSyntaxTree.Create(unit, parseOptions, path: fullScriptPath, encoding: Encoding.UTF8);
    }

    private static CSharpCompilation PromoteTailExpressionReturn(
        CSharpCompilation compilation,
        SyntaxTree wrappedTree)
    {
        var root = wrappedTree.GetCompilationUnitRoot();
        var lastExpr = root.GetAnnotatedNodes(LastExprAnnotation)
            .OfType<ExpressionStatementSyntax>()
            .FirstOrDefault();
        var trailingNull = root.GetAnnotatedNodes(TrailingNullReturnAnnotation)
            .OfType<ReturnStatementSyntax>()
            .FirstOrDefault();

        if (lastExpr is null || trailingNull is null)
            return compilation;

        var semanticModel = compilation.GetSemanticModel(wrappedTree);
        var typeInfo = semanticModel.GetTypeInfo(lastExpr.Expression);
        var exprType = typeInfo.Type;
        if (exprType is null ||
            exprType.SpecialType == SpecialType.System_Void ||
            exprType.TypeKind == TypeKind.Error)
        {
            return compilation;
        }

        var returnExpr = SyntaxFactory.ReturnStatement(
                SyntaxFactory.Token(SyntaxKind.ReturnKeyword).WithTrailingTrivia(SyntaxFactory.Space),
                lastExpr.Expression,
                SyntaxFactory.Token(SyntaxKind.SemicolonToken))
            .WithLeadingTrivia(lastExpr.GetLeadingTrivia())
            .WithTrailingTrivia(lastExpr.GetTrailingTrivia());

        var block = (BlockSyntax)lastExpr.Parent!;
        var updatedStatements = block.Statements
            .Where(s => s != trailingNull)
            .Select(s => s == lastExpr ? returnExpr : s);
        var newRoot = root.ReplaceNode(block, block.WithStatements(SyntaxFactory.List(updatedStatements)));
        var updatedTree = CSharpSyntaxTree.Create(
            newRoot,
            (CSharpParseOptions)wrappedTree.Options,
            wrappedTree.FilePath,
            Encoding.UTF8);

        return compilation.ReplaceSyntaxTree(wrappedTree, updatedTree);
    }

    private static List<UsingDirectiveSyntax> BuildDefaultUsings(
        SyntaxList<UsingDirectiveSyntax> userUsings,
        IReadOnlySet<string> loadedAssemblies)
    {
        var defaultNamespaces = new List<string>
        {
            "System",
            "System.Collections",
            "System.Collections.Generic",
            "System.IO",
            "System.Linq",
            "System.Reflection",
            "System.Text",
        };

        var hasUnity = loadedAssemblies.Contains("UnityEngine.CoreModule") || loadedAssemblies.Contains("UnityEngine");
        if (hasUnity)
        {
            defaultNamespaces.Add("UnityEngine");
            defaultNamespaces.Add("UnityEngine.SceneManagement");
        }

        if (loadedAssemblies.Contains("0Harmony"))
            defaultNamespaces.Add("HarmonyLib");

        if (loadedAssemblies.Contains("BepInEx.Core"))
            defaultNamespaces.Add("BepInEx");

        if (loadedAssemblies.Contains("Il2CppInterop.Runtime"))
            defaultNamespaces.Add("Il2CppInterop.Runtime");

        if (loadedAssemblies.Contains("Sfm.Mods.RuntimeMcp"))
            defaultNamespaces.Add("Sfm.Mods.RuntimeMcp");

        var existingNames = userUsings
            .Where(u => u.Alias is null && u.StaticKeyword.IsKind(SyntaxKind.None))
            .Select(u => u.Name?.ToString())
            .Where(n => !string.IsNullOrEmpty(n))
            .ToHashSet(StringComparer.Ordinal);

        var result = new List<UsingDirectiveSyntax>();
        foreach (var ns in defaultNamespaces)
        {
            if (existingNames.Add(ns))
                result.Add(SyntaxFactory.UsingDirective(SyntaxFactory.ParseName(ns)));
        }

        var hasObjectAlias = userUsings.Any(u => string.Equals(u.Alias?.Name.Identifier.ValueText, "Object", StringComparison.Ordinal));
        if (hasUnity && !hasObjectAlias)
        {
            result.Add(SyntaxFactory.UsingDirective(
                SyntaxFactory.NameEquals(SyntaxFactory.IdentifierName("Object")),
                SyntaxFactory.ParseName("UnityEngine.Object")));
        }

        result.AddRange(userUsings);
        return result;
    }

    private static TNode AttachLineDirective<TNode>(TNode node, int line, string filePath)
        where TNode : SyntaxNode
    {
        var directive = SyntaxFactory.Trivia(
            SyntaxFactory.LineDirectiveTrivia(
                SyntaxFactory.Literal(line),
                SyntaxFactory.Literal(filePath),
                isActive: true));

        var trivia = SyntaxFactory.TriviaList(directive, SyntaxFactory.CarriageReturnLineFeed)
            .AddRange(node.GetLeadingTrivia());
        return node.WithLeadingTrivia(trivia);
    }

    private static string FormatDiagnostic(Diagnostic diagnostic)
    {
        var span = diagnostic.Location.GetMappedLineSpan();
        var line = span.StartLinePosition.Line + 1;
        var column = span.StartLinePosition.Character + 1;
        return $"({line},{column}): error {diagnostic.Id}: {diagnostic.GetMessage()}";
    }

    private sealed class VoidReturnRewriter : CSharpSyntaxRewriter
    {
        public override SyntaxNode VisitSimpleLambdaExpression(SimpleLambdaExpressionSyntax node) => node;
        public override SyntaxNode VisitParenthesizedLambdaExpression(ParenthesizedLambdaExpressionSyntax node) => node;
        public override SyntaxNode VisitAnonymousMethodExpression(AnonymousMethodExpressionSyntax node) => node;
        public override SyntaxNode VisitLocalFunctionStatement(LocalFunctionStatementSyntax node) => node;

        public override SyntaxNode VisitReturnStatement(ReturnStatementSyntax node)
        {
            if (node.Expression is not null)
                return base.VisitReturnStatement(node)!;

            return node.WithReturnKeyword(SyntaxFactory.Token(SyntaxKind.ReturnKeyword).WithTrailingTrivia(SyntaxFactory.Space))
                .WithExpression(SyntaxFactory.LiteralExpression(SyntaxKind.NullLiteralExpression));
        }
    }
}
