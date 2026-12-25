namespace Sfm.UnityShaderCompiler.Protocols;

public interface IUscProtocol
{
    string ProtocolName { get; }

    bool DefaultLightmapRgbM { get; }

    void Handshake();

    UscInitializeResult InitializeCompiler(
        IReadOnlyList<string> includePaths,
        IReadOnlyDictionary<string, string> packageRedirects,
        string yamlConfig);

    UscPreprocessResult Preprocess(
        string source,
        string includeBaseDir,
        string relFilePath,
        UscPlatform buildPlatform);

    UscCompileResult CompileSnippet(
        string snippetBody,
        UscShaderStage stage,
        IReadOnlyList<string> platformKeywords,
        IReadOnlyList<string> userKeywords,
        string includeBaseDir,
        string relFilePath,
        UscPlatform platform,
        ulong requirements = 0,
        UscSourceLanguage sourceLanguage = UscSourceLanguage.Cg,
        ulong compileFlags = 0,
        UscGraphicsTier graphicsTier = UscGraphicsTier.Tier3,
        int startLine = 0,
        UscToolchain toolchain = UscToolchain.Default);

    UscPreprocessComputeResult PreprocessCompute(
        string source,
        string fileName,
        IReadOnlyList<string> platformKeywords,
        UscPlatform buildPlatform = UscPlatform.D3D11);

    UscCompileComputeResult CompileComputeKernel(
        string source,
        string fileName,
        string kernelName,
        IReadOnlyList<string> platformKeywords,
        IReadOnlyList<string> userKeywords,
        IReadOnlyDictionary<string, string>? kernelMacros = null,
        UscPlatform platform = UscPlatform.D3D11,
        UscPlatform buildPlatform = UscPlatform.D3D11,
        ulong compileFlags = 0,
        ulong requirements = 0,
        uint forceDxc = 0,
        uint forceFxc = 0,
        UscToolchain toolchain = UscToolchain.Default);

    void Shutdown();
}
