using System.Text;
using Sfm.Tools.Services;
using Sfm.Tools.Services.Unity.Yaml;

namespace Sfm.Tools.Commands.Unity;

internal static class UnityYamlFileTools
{
    public static readonly UTF8Encoding Utf8NoBom = UnityYamlFile.Utf8NoBom;

    public static readonly HashSet<string> AllYamlExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".unity", ".prefab", ".asset", ".controller", ".mat", ".anim", ".overrideController", ".playable", ".signal",
        ".mixer", ".mask", ".flare", ".lighting", ".terrainlayer", ".rendertexture",
    };

    public static readonly HashSet<string> SerializeRefExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".asset", ".prefab", ".unity",
    };

    public static List<string> EnumerateYamlFiles(string assetsDir, HashSet<string> extensions)
    {
        var files = new List<string>();
        var stack = new Stack<string>();
        stack.Push(assetsDir);

        while (stack.Count > 0)
        {
            var current = stack.Pop();
            foreach (var subDir in Directory.EnumerateDirectories(current))
            {
                var name = Path.GetFileName(subDir);
                if (name.StartsWith('.'))
                    continue;
                stack.Push(subDir);
            }

            foreach (var file in Directory.EnumerateFiles(current))
            {
                if (extensions.Contains(Path.GetExtension(file)))
                    files.Add(file);
            }
        }

        files.Sort(StringComparer.Ordinal);
        return files;
    }

    // Skip binary .asset blobs and heavy pure-geometry/baked Unity YAML assets
    // (Mesh, TerrainData, NavMeshData, OcclusionCullingData, LightProbes, LightingDataAsset).
    public static bool IsSkippableNonScriptAsset(string fullPath)
    {
        if (!Path.GetExtension(fullPath).Equals(".asset", StringComparison.OrdinalIgnoreCase))
            return false;

        Span<byte> buf = stackalloc byte[256];
        int read;
        using (var fs = File.OpenRead(fullPath))
            read = fs.Read(buf);

        var span = buf[..read];
        if (span.Length >= 3 && span[0] == 0xEF && span[1] == 0xBB && span[2] == 0xBF)
            span = span[3..];
        if (span.Length < 5)
            return true;

        var header = Encoding.ASCII.GetString(span);
        if (!header.StartsWith("%YAML", StringComparison.Ordinal))
            return true;

        return header.Contains("--- !u!43 ", StringComparison.Ordinal) ||
               header.Contains("--- !u!156 ", StringComparison.Ordinal) ||
               header.Contains("--- !u!238 ", StringComparison.Ordinal) ||
               header.Contains("--- !u!258 ", StringComparison.Ordinal) ||
               header.Contains("--- !u!363 ", StringComparison.Ordinal) ||
               header.Contains("--- !u!1120 ", StringComparison.Ordinal);
    }

    public static void WriteFileSafely(string projectDir, string fullPath, string content)
    {
        var relPath = UnityProjectPaths.NormalizeRelativePath(Path.GetRelativePath(projectDir, fullPath));
        UnityProjectPaths.ResolveWithin(projectDir, relPath);
        UnityProjectPaths.EnsureNoSymlinks(projectDir, fullPath);
        File.WriteAllText(fullPath, content, Utf8NoBom);
    }

    public static void DeleteFileSafely(string projectDir, string fullPath)
    {
        if (!File.Exists(fullPath) && !PathSafety.IsSymbolicLink(fullPath))
            return;
        var relPath = UnityProjectPaths.NormalizeRelativePath(Path.GetRelativePath(projectDir, fullPath));
        UnityProjectPaths.ResolveWithin(projectDir, relPath);
        UnityProjectPaths.EnsureNoSymlinks(projectDir, fullPath);
        File.Delete(fullPath);
    }
}
