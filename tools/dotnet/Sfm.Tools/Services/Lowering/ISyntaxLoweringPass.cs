using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Sfm.Tools.Services.Lowering;

public interface ISyntaxLoweringPass
{
    LanguageVersion IntroducedIn { get; }

    CompilationUnitSyntax Apply(CompilationUnitSyntax root, Dictionary<string, int> stats);
}

internal static class LoweringStatsExtensions
{
    public static void Bump(this Dictionary<string, int> stats, string key) =>
        stats[key] = stats.TryGetValue(key, out var count) ? count + 1 : 1;
}
