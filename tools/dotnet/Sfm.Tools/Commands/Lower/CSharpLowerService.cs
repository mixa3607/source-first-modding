using System.Text;
using JetBrains.Annotations;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.Extensions.Logging;
using Sfm.Common.Services;
using Sfm.Tools.Services.Lowering;
using Sfm.Tools.Services.Reconstruction;
using Sfm.Tools.Services.Roslyn;

namespace Sfm.Tools.Commands.Lower;

[UsedImplicitly(ImplicitUseTargetFlags.WithMembers)]
internal sealed record LowerResult(
    bool Passed,
    string TargetLanguageVersion,
    int FilesProcessed,
    int FilesModified,
    int SyntaxErrors,
    int? SemanticErrors,
    Dictionary<string, int> Rewrites,
    List<string> SampleErrors);

internal sealed class CSharpLowerService(
    CSharpSyntaxLowerer syntaxLowerer,
    LoweredAssemblyVerifier assemblyVerifier,
    ILogger<CSharpLowerService> logger)
{
    private readonly CSharpSyntaxLowerer _syntaxLowerer = syntaxLowerer;
    private readonly LoweredAssemblyVerifier _assemblyVerifier = assemblyVerifier;
    private readonly ILogger<CSharpLowerService> _logger = logger;

    public LowerResult Lower(
        string inputDir,
        string outputDir,
        string langVersion,
        string? dummyDllDir,
        string? assemblyName = null)
    {
        var targetVersion = _syntaxLowerer.ParseTargetLanguageVersion(langVersion);
        var fullInput = Path.GetFullPath(inputDir);
        var fullOutput = Path.GetFullPath(outputDir);
        if (!Directory.Exists(fullInput))
            throw new DirectoryNotFoundException($"Input directory not found: '{fullInput}'.");

        var resolvedAssemblyName = string.IsNullOrWhiteSpace(assemblyName)
            ? "Assembly-CSharp"
            : assemblyName.Trim();

        var csFiles = RoslynReferenceLoader.EnumerateCSharpFiles(fullInput);
        var rewrittenCount = 0;
        var stats = new Dictionary<string, int>(StringComparer.Ordinal);
        var loweredTrees = new List<SyntaxTree>(csFiles.Count);

        Directory.CreateDirectory(fullOutput);

        foreach (var file in csFiles)
        {
            var rel = Path.GetRelativePath(fullInput, file);
            var text = File.ReadAllText(file, Encoding.UTF8);
            var lowered = _syntaxLowerer.LowerSource(text, rel, targetVersion, stats);

            if (lowered.Modified)
                rewrittenCount++;

            var destPath = Path.GetFullPath(Path.Combine(fullOutput, rel));
            if (!File.Exists(destPath) || !string.Equals(File.ReadAllText(destPath, Encoding.UTF8), lowered.Text, StringComparison.Ordinal))
                FileOps.WriteAllTextUtf8(destPath, lowered.Text);

            loweredTrees.Add(lowered.TargetSyntaxTree);
        }

        var syntaxErrors = loweredTrees
            .SelectMany(t => t.GetDiagnostics())
            .Where(d => d.Severity == DiagnosticSeverity.Error)
            .ToArray();

        int? semanticErrorCount = null;
        var sampleErrors = syntaxErrors.Take(30).Select(d => d.ToString()).ToList();

        if (!string.IsNullOrWhiteSpace(dummyDllDir))
        {
            var semErrors = _assemblyVerifier.VerifySemantics(loweredTrees, dummyDllDir, resolvedAssemblyName);
            semanticErrorCount = semErrors.Count;
            foreach (var diag in semErrors.Take(Math.Max(0, 30 - sampleErrors.Count)))
                sampleErrors.Add(diag);
        }

        var passed = syntaxErrors.Length == 0 && (semanticErrorCount is null or 0);
        var displayVersion = targetVersion.ToDisplayString();

        var sourceCsproj = Path.Combine(fullInput, $"{resolvedAssemblyName}.csproj");
        if (File.Exists(sourceCsproj))
        {
            CsprojRetargeter.CopyWithLangVersion(
                sourceCsproj,
                Path.Combine(fullOutput, $"{resolvedAssemblyName}.csproj"),
                displayVersion);
        }

        _logger.LogInformation(
            "Lowered {Files} C# files ({Modified} modified, {SyntaxErrors} C# {LangVersion} syntax errors) to {OutputDir}",
            csFiles.Count, rewrittenCount, syntaxErrors.Length, displayVersion, fullOutput);

        return new LowerResult(
            passed,
            displayVersion,
            csFiles.Count,
            rewrittenCount,
            syntaxErrors.Length,
            semanticErrorCount,
            stats,
            sampleErrors);
    }
}
