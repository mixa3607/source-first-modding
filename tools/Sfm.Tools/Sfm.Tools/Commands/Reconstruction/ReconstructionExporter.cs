using System.Text;
using System.Text.Json;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.Extensions.Logging;
using Sfm.Tools.Commands.Reconstruction.Verification;

namespace Sfm.Tools.Commands.Reconstruction;

internal sealed class ReconstructionExporter(CandidateVerifier verifier, ILogger<ReconstructionExporter> logger)
{
    private const string AttributeFileName = "SfmReconstructionAttribute.cs";

    private const string AttributeSource = """
        using System;

        namespace Sfm;

        [AttributeUsage(AttributeTargets.Class | AttributeTargets.Struct | AttributeTargets.Interface | AttributeTargets.Enum | AttributeTargets.Delegate, Inherited = false)]
        internal sealed class ReconstructionAttribute : Attribute
        {
            public string Model { get; set; } = string.Empty;
            public string Run { get; set; } = string.Empty;
            public int Notes { get; set; }
        }
        """;

    private static readonly JsonSerializerOptions ReadJsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
    };

    private static readonly JsonSerializerOptions WriteJsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
    };

    private readonly CandidateVerifier _verifier = verifier;
    private readonly ILogger<ReconstructionExporter> _logger = logger;

    public ExportSummary Export(
        string repoRoot,
        string runsDir,
        string outputDir,
        IReadOnlyDictionary<string, string> verifiedOverrides,
        string assembly = "Assembly-CSharp")
    {
        var baselineDir = Path.GetFullPath(
            Path.Combine(repoRoot, "extracted", "decompiled-cs", "output", "cpp2il", assembly));
        if (!Directory.Exists(baselineDir))
        {
            throw new DirectoryNotFoundException(
                $"Baseline decompiled {assembly} directory not found at '{baselineDir}'. Run extracted/decompiled-cs/extract.sh first.");
        }

        var fullRunsDir = Path.GetFullPath(runsDir);
        if (!Directory.Exists(fullRunsDir))
            throw new DirectoryNotFoundException($"Runs directory not found at '{fullRunsDir}'.");

        var latestByType = CollectLatestPassed(repoRoot, fullRunsDir, verifiedOverrides, assembly);
        if (latestByType.Count == 0)
            throw new InvalidDataException($"No passed reconstruction tasks for '{assembly}' found in '{fullRunsDir}'.");

        var fullOutputDir = Path.GetFullPath(outputDir);
        var overridesDir = Path.Combine(fullOutputDir, "overrides", assembly);
        Directory.CreateDirectory(overridesDir);

        var writtenFiles = new HashSet<string>(StringComparer.Ordinal);
        var manifestEntries = new List<ManifestEntry>(latestByType.Count);

        var attrPath = Path.Combine(overridesDir, AttributeFileName);
        File.WriteAllText(attrPath, AttributeSource + "\n", new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
        writtenFiles.Add(Path.GetFullPath(attrPath));

        foreach (var candidate in latestByType.Values.OrderBy(c => c.FullType, StringComparer.Ordinal))
        {
            var relativePath = ResolveRelativePath(baselineDir, candidate.FullType);
            var source = File.ReadAllText(candidate.CandidatePath);
            var stamped = StampAttribute(source, candidate.FullType, candidate.Model, candidate.RunId,
                candidate.Notes.Count);

            var destPath = Path.GetFullPath(Path.Combine(overridesDir, relativePath));
            if (!destPath.StartsWith(overridesDir + Path.DirectorySeparatorChar, StringComparison.Ordinal))
                throw new InvalidDataException($"Resolved destination escapes overrides directory: '{destPath}'.");

            Directory.CreateDirectory(Path.GetDirectoryName(destPath)!);
            File.WriteAllText(destPath, stamped, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
            writtenFiles.Add(destPath);

            manifestEntries.Add(new ManifestEntry(
                candidate.FullType,
                relativePath.Replace('\\', '/'),
                candidate.Model,
                candidate.RunId,
                candidate.VerifiedAt,
                candidate.Notes));
        }

        var removedStale = RemoveStaleFiles(overridesDir, writtenFiles);
        var manifest = new ManifestDocument(1, assembly, manifestEntries.Count, manifestEntries);
        var manifestsDir = Path.Combine(fullOutputDir, "manifests");
        Directory.CreateDirectory(manifestsDir);
        var manifestPath = Path.Combine(manifestsDir, $"{assembly}.json");
        File.WriteAllText(
            manifestPath,
            JsonSerializer.Serialize(manifest, WriteJsonOptions) + "\n",
            new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));

        _logger.LogInformation(
            "Exported {Count} reconstructed classes to {OverridesDir} (removed {Stale} stale files)",
            manifestEntries.Count,
            overridesDir,
            removedStale);

        return new ExportSummary(manifestEntries.Count, manifestEntries.Count(e => e.Notes.Count > 0), removedStale,
            overridesDir, manifestPath);
    }

    private Dictionary<string, SelectedCandidate> CollectLatestPassed(
        string repoRoot,
        string runsDir,
        IReadOnlyDictionary<string, string> verifiedOverrides,
        string assembly)
    {
        var selected = new Dictionary<string, SelectedCandidate>(StringComparer.Ordinal);
        var matchedOverrides = new HashSet<string>(StringComparer.Ordinal);

        foreach (var runPath in Directory.EnumerateDirectories(runsDir).OrderBy(Path.GetFileName, StringComparer.Ordinal))
        {
            var summaryPath = Path.Combine(runPath, "summary.json");
            if (!File.Exists(summaryPath))
                continue;

            var summary = JsonSerializer.Deserialize<RunSummaryJson>(File.ReadAllText(summaryPath), ReadJsonOptions);
            if (summary?.Tasks is null)
                continue;

            var runAssembly = string.IsNullOrWhiteSpace(summary.Assembly) ? "Assembly-CSharp" : summary.Assembly;
            if (!string.Equals(runAssembly, assembly, StringComparison.OrdinalIgnoreCase))
                continue;

            var runId = summary.BatchId ?? Path.GetFileName(runPath);
            var verifiedAt = summary.FinishedAt ?? summary.StartedAt ?? runId;
            var model = summary.Model ?? "unknown";

            foreach (var task in summary.Tasks)
            {
                if (string.IsNullOrEmpty(task.FullType))
                    continue;

                var isOverride = verifiedOverrides.TryGetValue(task.FullType, out var allowedRun) &&
                                 string.Equals(allowedRun, runId, StringComparison.Ordinal);
                if (!string.Equals(task.Status, "passed", StringComparison.Ordinal) && !isOverride)
                    continue;

                var taskDir = ResolveTaskDirectory(runPath, task);
                var candidatePath = Path.Combine(taskDir, "Candidate.cs");
                if (!File.Exists(candidatePath))
                    throw new FileNotFoundException($"Missing Candidate.cs for '{task.FullType}' in run '{runId}'.", candidatePath);

                if (isOverride)
                {
                    var factsPath = Path.Combine(taskDir, "native-facts.json");
                    var facts = JsonSerializer.Deserialize<NativeFacts?>(File.ReadAllText(factsPath), ReadJsonOptions);
                    var extraFactsPath = Path.Combine(taskDir, "extra-native-facts.json");
                    var extraFacts = File.Exists(extraFactsPath)
                        ? JsonSerializer.Deserialize<ExtraNativeFacts?>(File.ReadAllText(extraFactsPath), ReadJsonOptions)
                        : null;
                    var check = _verifier.Check(
                        repoRoot,
                        task.FullType,
                        File.ReadAllText(candidatePath),
                        facts,
                        extraFacts,
                        assembly: assembly);
                    if (!check.Passed)
                        throw new InvalidDataException($"Verified override '{task.FullType}={runId}' failed live verification.");
                    matchedOverrides.Add(task.FullType);
                }

                var notes = (task.Notes ?? [])
                    .Where(n => !string.IsNullOrWhiteSpace(n.Message))
                    .Select(n => new ManifestNote(n.Category ?? n.Kind ?? "note", n.Message!.Trim()))
                    .ToList();

                if (!selected.TryGetValue(task.FullType, out var prev) ||
                    string.CompareOrdinal(verifiedAt, prev.VerifiedAt) >= 0)
                {
                    selected[task.FullType] = new SelectedCandidate(
                        task.FullType, runId, verifiedAt, model, candidatePath, notes);
                }
            }
        }

        foreach (var (typeName, runId) in verifiedOverrides)
        {
            if (!matchedOverrides.Contains(typeName))
                throw new InvalidDataException($"Verified override '{typeName}={runId}' was not found in '{runsDir}'.");
        }

        return selected;
    }

    private static string ResolveTaskDirectory(string runPath, RunTaskJson task)
    {
        if (!string.IsNullOrEmpty(task.Directory))
        {
            var combined = Path.IsPathRooted(task.Directory)
                ? task.Directory
                : Path.Combine(runPath, task.Directory);
            if (Directory.Exists(combined))
                return combined;
        }

        var prefix = $"{task.Index + 1:D2}-{task.FullType}";
        var direct = Path.Combine(runPath, prefix);
        if (Directory.Exists(direct))
            return direct;

        var match = Directory.EnumerateDirectories(runPath)
            .FirstOrDefault(d => Path.GetFileName(d).EndsWith($"-{task.FullType}", StringComparison.Ordinal));
        return match ?? throw new DirectoryNotFoundException(
            $"Could not find task directory for '{task.FullType}' in '{runPath}'.");
    }

    private static string ResolveRelativePath(string baselineDir, string fullType)
    {
        var relative = TypeNameHelper.StripGenericArgs(fullType).Replace('.', Path.DirectorySeparatorChar) + ".cs";
        var fullBaseline = Path.GetFullPath(Path.Combine(baselineDir, relative));
        if (!fullBaseline.StartsWith(baselineDir + Path.DirectorySeparatorChar, StringComparison.Ordinal))
            throw new InvalidDataException($"Type '{fullType}' resolves outside baseline directory.");
        if (!File.Exists(fullBaseline))
            throw new FileNotFoundException($"Baseline C# file not found for type '{fullType}': '{relative}'.", fullBaseline);
        return relative;
    }

    internal static string StampAttribute(string source, string fullType, string model, string runId, int notesCount)
    {
        var parseOptions = new CSharpParseOptions(LanguageVersion.CSharp14);
        var tree = CSharpSyntaxTree.ParseText(source, parseOptions);
        var syntaxErrors = tree.GetDiagnostics().Where(d => d.Severity == DiagnosticSeverity.Error).ToList();
        if (syntaxErrors.Count > 0)
        {
            throw new InvalidDataException(
                $"Syntax error in reconstructed '{fullType}': {syntaxErrors[0].GetMessage()}");
        }

        var root = tree.GetRoot();
        var targetDecl = FindTargetTypeDeclaration(root, fullType)
                         ?? throw new InvalidDataException($"Target type declaration '{fullType}' not found in Candidate.cs.");

        var newline = source.Contains("\r\n", StringComparison.Ordinal) ? "\r\n" : "\n";
        var leadingTrivia = targetDecl.GetLeadingTrivia();
        var indent = ExtractIndent(leadingTrivia);

        var attrText =
            $"[Sfm.Reconstruction(Model = {SymbolDisplay.FormatLiteral(model, quote: true)}, Run = {SymbolDisplay.FormatLiteral(runId, quote: true)}, Notes = {notesCount})]";
        var parsedAttrList = SyntaxFactory.ParseCompilationUnit($"{attrText}\nclass _Dummy {{}}")
            .Members.OfType<ClassDeclarationSyntax>().Single().AttributeLists[0];

        // Remove any prior Sfm.Reconstruction attribute lists for idempotency.
        var cleanedLists = targetDecl.AttributeLists
            .Where(al => !al.Attributes.All(IsReconstructionAttribute))
            .ToList();

        var newAttrList = parsedAttrList
            .WithLeadingTrivia(leadingTrivia)
            .WithTrailingTrivia(SyntaxFactory.EndOfLine(newline));

        MemberDeclarationSyntax updatedDecl;
        if (cleanedLists.Count > 0)
        {
            cleanedLists[0] = cleanedLists[0].WithLeadingTrivia(SyntaxFactory.Whitespace(indent));
            cleanedLists.Insert(0, newAttrList);
            updatedDecl = targetDecl.WithAttributeLists(SyntaxFactory.List(cleanedLists));
        }
        else
        {
            var strippedTarget = targetDecl.WithLeadingTrivia(SyntaxFactory.Whitespace(indent));
            updatedDecl = strippedTarget.WithAttributeLists(SyntaxFactory.SingletonList(newAttrList));
        }

        var updatedSource = root.ReplaceNode(targetDecl, updatedDecl).ToFullString();
        var verifyTree = CSharpSyntaxTree.ParseText(updatedSource, parseOptions);
        var postErrors = verifyTree.GetDiagnostics().Where(d => d.Severity == DiagnosticSeverity.Error).ToList();
        if (postErrors.Count > 0)
        {
            throw new InvalidDataException(
                $"Stamped '{fullType}' failed syntax verification: {postErrors[0].GetMessage()}");
        }

        return updatedSource;
    }

    private static bool IsReconstructionAttribute(AttributeSyntax attr)
    {
        var text = attr.Name.ToString();
        return text is "Sfm.Reconstruction" or "Sfm.ReconstructionAttribute"
            or "global::Sfm.Reconstruction" or "global::Sfm.ReconstructionAttribute";
    }

    private static MemberDeclarationSyntax? FindTargetTypeDeclaration(SyntaxNode root, string fullType)
    {
        var (expectedNs, expectedName, expectedArity) = TypeNameHelper.SplitGenericArity(fullType);

        foreach (var decl in root.DescendantNodes().OfType<MemberDeclarationSyntax>())
        {
            if (decl is not (BaseTypeDeclarationSyntax or DelegateDeclarationSyntax))
                continue;
            if (decl.Parent is BaseTypeDeclarationSyntax)
                continue;
            var identifier = decl switch
            {
                BaseTypeDeclarationSyntax baseType => baseType.Identifier.ValueText,
                DelegateDeclarationSyntax delegateDecl => delegateDecl.Identifier.ValueText,
                _ => string.Empty,
            };
            if (!string.Equals(identifier, expectedName, StringComparison.Ordinal))
                continue;
            var actualArity = decl switch
            {
                TypeDeclarationSyntax typeDecl => typeDecl.TypeParameterList?.Parameters.Count ?? 0,
                DelegateDeclarationSyntax delegateDecl => delegateDecl.TypeParameterList?.Parameters.Count ?? 0,
                _ => 0,
            };
            if (actualArity != expectedArity)
                continue;

            var nsParts = new Stack<string>();
            for (var parent = decl.Parent; parent is not null; parent = parent.Parent)
            {
                if (parent is BaseNamespaceDeclarationSyntax nsDecl)
                    nsParts.Push(nsDecl.Name.ToString());
            }

            var actualNs = string.Join('.', nsParts);
            if (string.Equals(actualNs, expectedNs, StringComparison.Ordinal))
                return decl;
        }

        return null;
    }

    private static string ExtractIndent(SyntaxTriviaList trivia)
    {
        for (var i = trivia.Count - 1; i >= 0; i--)
        {
            if (trivia[i].IsKind(SyntaxKind.WhitespaceTrivia))
                return trivia[i].ToFullString();
            if (trivia[i].IsKind(SyntaxKind.EndOfLineTrivia))
                return string.Empty;
        }

        return string.Empty;
    }

    private static int RemoveStaleFiles(string overridesDir, HashSet<string> keep)
    {
        var removed = 0;
        foreach (var file in Directory.EnumerateFiles(overridesDir, "*.cs", SearchOption.AllDirectories))
        {
            var full = Path.GetFullPath(file);
            if (keep.Contains(full))
                continue;
            File.Delete(full);
            removed++;
        }

        foreach (var dir in Directory.EnumerateDirectories(overridesDir, "*", SearchOption.AllDirectories)
                     .OrderByDescending(d => d.Length))
        {
            if (!Directory.EnumerateFileSystemEntries(dir).Any())
                Directory.Delete(dir);
        }

        return removed;
    }

    private sealed record SelectedCandidate(
        string FullType,
        string RunId,
        string VerifiedAt,
        string Model,
        string CandidatePath,
        List<ManifestNote> Notes);

    // ReSharper disable ClassNeverInstantiated.Local
    // ReSharper disable UnusedAutoPropertyAccessor.Local
    private sealed class RunSummaryJson
    {
        public string? BatchId { get; set; }
        public string? Assembly { get; set; }
        public string? StartedAt { get; set; }
        public string? FinishedAt { get; set; }
        public string? Model { get; set; }
        public List<RunTaskJson>? Tasks { get; set; }
    }

    private sealed class RunTaskJson
    {
        public int Index { get; set; }
        public string? FullType { get; set; }
        public string? Directory { get; set; }
        public string? Status { get; set; }
        public List<RunNoteJson>? Notes { get; set; }
    }

    private sealed class RunNoteJson
    {
        public string? Category { get; set; }
        public string? Kind { get; set; }
        public string? Message { get; set; }
    }
    // ReSharper restore UnusedAutoPropertyAccessor.Local
    // ReSharper restore ClassNeverInstantiated.Local
}

// ReSharper disable NotAccessedPositionalProperty.Global
internal sealed record ManifestNote(string Category, string Message);

internal sealed record ManifestEntry(
    string FullType,
    string Path,
    string Model,
    string Run,
    string VerifiedAt,
    List<ManifestNote> Notes);

internal sealed record ManifestDocument(
    int SchemaVersion,
    string Assembly,
    int Count,
    List<ManifestEntry> Classes);

internal sealed record ExportSummary(
    int ExportedCount,
    int ClassesWithNotes,
    int RemovedStaleFiles,
    string OverridesDirectory,
    string ManifestPath);
