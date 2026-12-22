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
        UscPlatform platform);

    void Shutdown();
}
