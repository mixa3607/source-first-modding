using Sfm.Tools.Services.Il2Cpp;
using Sfm.Tools.Services.Mono;
using Sfm.Tools.Services.Reconstruction.Analysis;
using Sfm.Tools.Services.Roslyn;

namespace Sfm.Tools.Services.Reconstruction.Verification;

public interface ICandidateVerifier
{
    CheckResult CheckIl2Cpp(Il2CppVerificationOptions options);

    CheckResult CheckMono(MonoVerificationOptions options);
}

internal sealed class CandidateVerifier(
    IReferenceModuleLoader moduleLoader,
    CandidateCompiler compiler,
    IArtifactScanner artifactScanner,
    Il2CppContractVerifier il2CppContractVerifier,
    NativeFactsVerifier nativeFactsVerifier,
    IMonoCilFactExtractor monoFactExtractor,
    MonoContractVerifier monoContractVerifier,
    MonoFactsVerifier monoFactsVerifier) : ICandidateVerifier
{
    private static readonly string[] UnsafeCalleePrefixes =
    [
        "Unity.Collections.LowLevel.Unsafe.UnsafeUtility$$MemCpy",
        "Unity.Collections.LowLevel.Unsafe.UnsafeUtility$$MemSet",
        "Unity.Collections.LowLevel.Unsafe.UnsafeUtility$$MemMove",
        "Unity.Collections.LowLevel.Unsafe.UnsafeUtility$$MemCmp",
        "Unity.Collections.LowLevel.Unsafe.UnsafeUtility$$MemClear",
        "Unity.Collections.LowLevel.Unsafe.UnsafeUtility$$Malloc",
        "Unity.Collections.LowLevel.Unsafe.UnsafeUtility$$Free",
        "Unity.Collections.LowLevel.Unsafe.UnsafeUtility$$AddressOf",
        "Unity.Collections.LowLevel.Unsafe.UnsafeUtility$$CopyStructureToPtr",
        "Unity.Collections.LowLevel.Unsafe.UnsafeUtility$$CopyPtrToStructure",
        "Unity.Collections.LowLevel.Unsafe.UnsafeUtility$$ReadArrayElement",
        "Unity.Collections.LowLevel.Unsafe.UnsafeUtility$$WriteArrayElement",
        "System.Runtime.CompilerServices.Unsafe$$AsPointer",
        "System.Runtime.CompilerServices.Unsafe$$CopyBlock",
        "System.Runtime.CompilerServices.Unsafe$$InitBlock",
    ];

    private readonly IReferenceModuleLoader _moduleLoader = moduleLoader;
    private readonly CandidateCompiler _compiler = compiler;
    private readonly IArtifactScanner _artifactScanner = artifactScanner;
    private readonly Il2CppContractVerifier _il2CppContractVerifier = il2CppContractVerifier;
    private readonly NativeFactsVerifier _nativeFactsVerifier = nativeFactsVerifier;
    private readonly IMonoCilFactExtractor _monoFactExtractor = monoFactExtractor;
    private readonly MonoContractVerifier _monoContractVerifier = monoContractVerifier;
    private readonly MonoFactsVerifier _monoFactsVerifier = monoFactsVerifier;

    public CheckResult CheckMono(MonoVerificationOptions options)
    {
        var monoFacts = _monoFactExtractor.Extract(options.ManagedDir, options.Assembly, options.FullType);
        var (compilation, syntaxTree, compileErrors) = _compiler.Compile(
            options.ManagedDir,
            options.ReferenceCacheDir,
            options.Source,
            options.FullType,
            options.Assembly,
            allowUnsafe: monoFacts.TargetUsesUnsafe);

        var (artifacts, _) = _artifactScanner.Scan(
            options.Source,
            syntaxTree,
            compilation,
            monoFacts.MethodSizes,
            monoFacts.PureNoopMethods,
            targetFullType: options.FullType,
            allowUnsafe: monoFacts.TargetUsesUnsafe,
            observedExceptions: monoFacts.ObservedExceptions,
            isMono: true);

        var contractMismatches = _monoContractVerifier.Verify(
            options.ManagedDir, monoFacts.TargetType, options.FullType, compilation, syntaxTree, options.Assembly);

        var (semanticMismatches, semanticWarnings) = compileErrors.Count == 0
            ? _monoFactsVerifier.Verify(monoFacts, compilation, syntaxTree, options.Assembly)
            : (new List<string>(), new List<string>());

        var coverage = new NativeCoverage(monoFacts.Methods.Count, monoFacts.Methods.Count, []);
        return new CheckResult(
            artifacts,
            compileErrors,
            contractMismatches,
            semanticMismatches,
            semanticWarnings,
            coverage);
    }

    public CheckResult CheckIl2Cpp(Il2CppVerificationOptions options)
    {
        using var index = new Il2CppIndex(options.Il2CppDatabasePath);
        var binaryMeta = Il2CppBinaryInspector.LoadMethodMetadata(
            options.GameAssemblyPath, index, options.FullType, options.Assembly);
        var (methods, coverage) = NativeFacts.Validate(options.Facts, options.FullType, binaryMeta.NativeAddresses);
        var validatedExtra = options.ExtraFacts is not null ? ExtraNativeFacts.Validate(options.ExtraFacts) : null;

        var allowUnsafe = TargetTypeUsesUnsafe(options.Cpp2IlOutputDir, options.Assembly, options.FullType) ||
                          NativeFactsUseUnsafe(methods, validatedExtra);
        var (compilation, syntaxTree, compileErrors) = _compiler.Compile(
            options.Cpp2IlOutputDir,
            options.ReferenceCacheDir,
            options.Source,
            options.FullType,
            options.Assembly,
            allowUnsafe: allowUnsafe);

        List<ExtraMethodFacts>? extraTargetMethods = null;
        if (validatedExtra is not null)
        {
            var genericTargetVas = index.GetAllGenericMethodVas(options.FullType);
            extraTargetMethods = validatedExtra.Where(m => genericTargetVas.Contains(m.Address)).ToList();
        }

        var observedExceptions = NativeFacts.CollectObservedExceptions(methods, extraTargetMethods);
        var (artifacts, unresolvedGenericExceptionMethods) = _artifactScanner.Scan(
            options.Source,
            syntaxTree,
            compilation,
            binaryMeta.MethodSizes,
            binaryMeta.PureNoopMethods,
            targetFullType: options.FullType,
            allowUnsafe: allowUnsafe,
            observedExceptions: observedExceptions);

        var contractMismatches = _il2CppContractVerifier.Verify(
            index, options.FullType, compilation, syntaxTree, options.Assembly, options.Cpp2IlOutputDir);

        List<string> semanticMismatches = [];
        List<string> semanticWarnings = [];
        List<long> requestedCalleeVas = [];
        if (compileErrors.Count == 0)
        {
            (semanticMismatches, semanticWarnings, requestedCalleeVas) = _nativeFactsVerifier.Verify(
                index,
                options.FullType,
                methods,
                compilation,
                syntaxTree,
                binaryMeta.NativeAddresses,
                validatedExtra,
                options.Assembly,
                options.IcfAliases,
                options.UserAssemblies);
        }

        List<long>? requestedExtraFacts = null;
        if (validatedExtra is null && compileErrors.Count == 0 && contractMismatches.Count == 0)
        {
            var requested = new HashSet<long>(requestedCalleeVas);
            if (unresolvedGenericExceptionMethods.Count > 0)
            {
                foreach (var va in index.GetGenericMethodVas(options.FullType, unresolvedGenericExceptionMethods))
                    requested.Add(va);
            }

            if (requested.Count > 0)
                requestedExtraFacts = requested.Order().ToList();
        }

        return new CheckResult(
            artifacts,
            compileErrors,
            contractMismatches,
            semanticMismatches,
            semanticWarnings,
            coverage,
            requestedExtraFacts);
    }

    private bool TargetTypeUsesUnsafe(string refDir, string assembly, string fullType)
    {
        var dllPath = Path.Combine(refDir, $"{assembly}.dll");
        if (!File.Exists(dllPath))
            return false;

        var module = _moduleLoader.Load(dllPath);
        var refType = _moduleLoader.FindType(module, TypeNameHelper.ToMetadataName(fullType));
        return refType is not null && ReferenceModuleLoader.TypeTreeUsesUnsafe(refType);
    }

    private static bool NativeFactsUseUnsafe(
        IReadOnlyList<NativeMethodFacts> methods,
        IReadOnlyList<ExtraMethodFacts>? extraFacts)
    {
        foreach (var method in methods)
        {
            if (HasUnsafeCallee(method.Callees))
                return true;
        }

        if (extraFacts is not null)
        {
            foreach (var extra in extraFacts)
            {
                if (HasUnsafeCallee(extra.Callees))
                    return true;
            }
        }

        return false;
    }

    private static bool HasUnsafeCallee(IReadOnlyList<string> callees)
    {
        foreach (var callee in callees)
        {
            foreach (var prefix in UnsafeCalleePrefixes)
            {
                if (callee.StartsWith(prefix, StringComparison.Ordinal))
                    return true;
            }
        }

        return false;
    }
}
