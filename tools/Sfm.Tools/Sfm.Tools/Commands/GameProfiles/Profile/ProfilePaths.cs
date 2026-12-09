namespace Sfm.Tools.Commands.GameProfiles.Profile;

internal static class ProfilePaths
{
    private const string VirtualRoot = "/__virtual__";

    public static void CheckDirectories(string path)
    {
        for (var dir = new DirectoryInfo(path); dir != null; dir = dir.Parent)
        {
            if (dir.LinkTarget != null)
            {
                throw new IOException($"Output or source directory is a symbolic link: {dir.FullName}");
            }
        }
    }

    public static string ResolvePath(string root, string path)
    {
        var resolved = Path.GetFullPath(path.TrimStart('/'), root);
        if (!Within(resolved, root))
        {
            throw new IOException($"Path escapes its root: {path}");
        }

        return resolved;
    }

    public static string NormalizeVirtualPath(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            throw new ArgumentException("Operation path cannot be empty.");
        }

        if (path.Contains('\\'))
        {
            throw new ArgumentException($"Operation path cannot contain backslashes: {path}");
        }

        var resolved = Path.GetFullPath(path.TrimStart('/'), VirtualRoot);
        if (!Within(resolved, VirtualRoot))
        {
            throw new IOException($"Path escapes its root: {path}");
        }

        return resolved == VirtualRoot ? string.Empty : resolved[(VirtualRoot.Length + 1)..];
    }

    public static string CombineVirtual(string parent, string name) =>
        string.IsNullOrEmpty(parent) ? name : $"{parent}/{name}";

    public static string GetParentVirtualPath(string virtualPath)
    {
        var separator = virtualPath.LastIndexOf('/');
        return separator < 0 ? string.Empty : virtualPath[..separator];
    }

    public static bool Within(string path, string root) =>
        path == root || path.StartsWith(Path.TrimEndingDirectorySeparator(root) + '/', StringComparison.Ordinal);
}
