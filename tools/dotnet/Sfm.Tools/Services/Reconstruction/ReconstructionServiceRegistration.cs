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
            .AddSingleton<Il2CppMetadataIndexBuilder>()
            .AddSingleton<MonoMetadataIndexBuilder>()
            .AddSingleton<MonoIlDisassembler>()
            .AddSingleton<MonoCilFactExtractor>()
            .AddSingleton<GameAssemblyPeInspector>()
            .AddSingleton<CandidateCompiler>()
            .AddSingleton<ArtifactScanner>()
            .AddSingleton<AttributeContractVerifier>()
            .AddSingleton<MemberContractVerifier>()
            .AddSingleton<SemanticFactVerifier>()
            .AddSingleton<NativeFactsVerifier>()
            .AddSingleton<MonoFactsVerifier>()
            .AddSingleton<CandidateVerifier>()
            .AddSingleton<ReconstructionTriageAnalyzer>()
            .AddSingleton<CsprojRetargeter>()
            .AddSingleton<AssemblyDecompiler>();
}
