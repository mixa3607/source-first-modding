namespace Sfm.Tools.Services.Unity.Shaders;

internal static class UnityShaderFileNames
{
    public const string DxbcSuffix = ".dxbc";
    public const string DecompiledHlslSuffix = ".3dmigoto.hlsl";
    public const string AnnotatedHlslSuffix = ".annotated.hlsl";

    public static string ReplaceDxbcSuffix(string dxbcPath, string newSuffix) =>
        dxbcPath.EndsWith(DxbcSuffix, StringComparison.OrdinalIgnoreCase)
            ? dxbcPath[..^DxbcSuffix.Length] + newSuffix
            : dxbcPath + newSuffix;
}
