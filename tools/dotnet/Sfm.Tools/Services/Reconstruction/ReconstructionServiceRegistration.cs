using Microsoft.Extensions.DependencyInjection;
using Sfm.Tools.Services.Il2Cpp;
using Sfm.Tools.Services.Mono;
using Sfm.Tools.Services.Reconstruction.Analysis;
using Sfm.Tools.Services.Reconstruction.Triage;
using Sfm.Tools.Services.Reconstruction.Verification;

namespace Sfm.Tools.Services.Reconstruction;

public static class ReconstructionServiceRegistration
{
    public static IServiceCollection AddReconstructionServices(this IServiceCollection services) =>
        services
            .AddSingleton<IIl2CppMetadataIndexBuilder, Il2CppMetadataIndexBuilder>()
            .AddSingleton<IMonoMetadataIndexBuilder, MonoMetadataIndexBuilder>()
            .AddSingleton<IMonoIlDisassembler, MonoIlDisassembler>()
            .AddSingleton<IMonoCilFactExtractor, MonoCilFactExtractor>()
            .AddSingleton<IGameAssemblyPeInspector, GameAssemblyPeInspector>()
            .AddSingleton<CandidateCompiler>()
            .AddSingleton<IArtifactScanner, ArtifactScanner>()
            .AddSingleton<AttributeContractVerifier>()
            .AddSingleton<MemberContractVerifier>()
            .AddSingleton<Il2CppContractVerifier>()
            .AddSingleton<SemanticFactVerifier>()
            .AddSingleton<NativeFactsVerifier>()
            .AddSingleton<MonoContractVerifier>()
            .AddSingleton<MonoFactsVerifier>()
            .AddSingleton<ICandidateVerifier, CandidateVerifier>()
            .AddSingleton<IReconstructionTriageAnalyzer, ReconstructionTriageAnalyzer>()
            .AddSingleton<ICsprojRetargeter, CsprojRetargeter>();
}
