using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Sfm.Tools.Services.Lowering;

public interface ISyntaxLoweringPass
{
    LanguageVersion IntroducedIn { get; }

    CompilationUnitSyntax Apply(CompilationUnitSyntax root, Dictionary<string, int> stats);
}
