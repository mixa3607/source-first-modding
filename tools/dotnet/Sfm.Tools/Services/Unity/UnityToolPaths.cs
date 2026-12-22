using Sfm.Common.Services;
using Sfm.Common.Services.Config;

namespace Sfm.Tools.Services.Unity;

internal static class UnityToolPaths
{
    public static string? ResolveDecompilerPath(
        RepoConfigService configService,
        string? explicitPath,
        string? fallbackStartDir = null,
        bool throwIfExplicitMissing = false)
    {
        if (!string.IsNullOrWhiteSpace(explicitPath))
        {
            var full = Path.GetFullPath(explicitPath);
            if (throwIfExplicitMissing && !File.Exists(full))
                throw new FileNotFoundException($"Decompiler executable not found: '{full}'.", full);
            return full;
        }

        foreach (var probe in new[] { fallbackStartDir, AppContext.BaseDirectory })
        {
            try
            {
                var root = configService.FindRepoRoot(probe);
                var candidate = Path.Combine(root, "vendor", "3dmigoto", "install", "cmd_Decompiler.exe");
                if (File.Exists(candidate))
                    return candidate;
            }
            catch (ConfigUsageException)
            {
            }
        }

        return null;
    }

    public static async Task<string> ResolveUnityEditorRootAsync(
        RepoConfigService configService,
        string? explicitUnityDir,
        string? repoRoot,
        string? fallbackProbePath,
        CancellationToken cancellationToken)
    {
        if (!string.IsNullOrWhiteSpace(explicitUnityDir))
            return explicitUnityDir;

        string? unityExe = null;
        try
        {
            var resolvedRoot = configService.FindRepoRoot(repoRoot ?? fallbackProbePath);
            var config = configService.Load(resolvedRoot);
            if (config.TryBind<string>("unityProject.unityExe", out var configured) &&
                !string.IsNullOrWhiteSpace(configured))
            {
                unityExe = configured;
            }
        }
        catch (ConfigUsageException)
        {
        }

        if (string.IsNullOrWhiteSpace(unityExe))
            unityExe = Environment.GetEnvironmentVariable("UNITY_EXE");

        if (string.IsNullOrWhiteSpace(unityExe))
        {
            throw new InvalidOperationException(
                "Unity Editor directory not provided (--unity-dir), 'unityProject.unityExe' is not configured in game.local.yaml, and UNITY_EXE is not set.");
        }

        var hostExe = await WslInterop.ResolveHostPathAsync(unityExe, cancellationToken);
        var editorDir = Path.GetDirectoryName(hostExe);
        var rootDir = string.IsNullOrEmpty(editorDir) ? null : Path.GetDirectoryName(editorDir);
        return string.IsNullOrEmpty(rootDir) ? hostExe : rootDir;
    }
}
