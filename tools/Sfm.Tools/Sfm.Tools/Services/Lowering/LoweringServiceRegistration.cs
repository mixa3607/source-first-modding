using Microsoft.Extensions.DependencyInjection;
using Sfm.Tools.Services.Lowering.Passes;

namespace Sfm.Tools.Services.Lowering;

public static class LoweringServiceRegistration
{
    public static IServiceCollection AddLoweringServices(this IServiceCollection services) =>
        services
            .AddSingleton<ISyntaxLoweringPass, FieldKeywordAutoPropertyPass>()
            .AddSingleton<ISyntaxLoweringPass, PrimaryConstructorPass>()
            .AddSingleton<ISyntaxLoweringPass, FileScopedNamespacePass>()
            .AddSingleton<ICSharpSyntaxLowerer, CSharpSyntaxLowerer>()
            .AddSingleton<ILoweredAssemblyVerifier, LoweredAssemblyVerifier>();
}
