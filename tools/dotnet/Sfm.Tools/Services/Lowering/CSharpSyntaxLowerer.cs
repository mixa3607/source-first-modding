using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Sfm.Tools.Services.Lowering;

public sealed record LoweredSource(
    string Text,
    bool Modified,
    SyntaxTree TargetSyntaxTree);

public interface ICSharpSyntaxLowerer
{
    LanguageVersion ParseTargetLanguageVersion(string langVersion);

    LoweredSource LowerSource(
        string sourceText,
        string relativePath,
        LanguageVersion targetVersion,
        Dictionary<string, int> rewriteStats);
}

internal sealed class CSharpSyntaxLowerer(IEnumerable<ISyntaxLoweringPass> passes) : ICSharpSyntaxLowerer
{
    private static readonly CSharpParseOptions ParseLatest =
        CSharpParseOptions.Default.WithLanguageVersion(LanguageVersion.CSharp14);

    private readonly ISyntaxLoweringPass[] _orderedPasses = passes
        .OrderByDescending(p => p.IntroducedIn)
        .ToArray();

    public LanguageVersion ParseTargetLanguageVersion(string langVersion)
    {
        if (string.IsNullOrWhiteSpace(langVersion) ||
            !LanguageVersionFacts.TryParse(langVersion.Trim(), out var parsed) ||
            parsed is LanguageVersion.Default or LanguageVersion.Latest or LanguageVersion.LatestMajor or LanguageVersion.Preview)
        {
            throw new ArgumentException(
                $"Invalid or non-concrete C# language version '{langVersion}'. Specify an explicit version such as '8.0' or '9.0'.",
                nameof(langVersion));
        }

        return parsed;
    }

    public LoweredSource LowerSource(
        string sourceText,
        string relativePath,
        LanguageVersion targetVersion,
        Dictionary<string, int> rewriteStats)
    {
        var tree = CSharpSyntaxTree.ParseText(sourceText, ParseLatest, path: relativePath);
        var nextRoot = (CompilationUnitSyntax)tree.GetRoot();

        foreach (var pass in _orderedPasses)
        {
            if (pass.IntroducedIn > targetVersion)
                nextRoot = pass.Apply(nextRoot, rewriteStats);
        }

        var nextText = nextRoot.ToFullString();
        var modified = !string.Equals(sourceText, nextText, StringComparison.Ordinal);
        var parseTarget = CSharpParseOptions.Default.WithLanguageVersion(targetVersion);
        var targetTree = CSharpSyntaxTree.ParseText(nextText, parseTarget, path: relativePath);

        return new LoweredSource(nextText, modified, targetTree);
    }
}
