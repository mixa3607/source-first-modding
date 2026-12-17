using Microsoft.Extensions.DependencyInjection;
using Sfm.Tools.Services.Polish.Analysis;
using Sfm.Tools.Services.Polish.Planning;
using Sfm.Tools.Services.Polish.Verification;

namespace Sfm.Tools.Services.Polish;

public static class PolishServiceRegistration
{
    public static IServiceCollection AddPolishServices(this IServiceCollection services) =>
        services
            .AddSingleton<ICompilationReferenceIndexBuilder, CompilationReferenceIndexBuilder>()
            .AddSingleton<IPolishCodeInspector, PolishCodeInspector>()
            .AddSingleton<IPolishPlanApplier, PolishPlanApplier>()
            .AddSingleton<IIlEquivalenceVerifier, IlEquivalenceVerifier>();
}
