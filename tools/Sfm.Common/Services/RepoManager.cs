namespace Sfm.Common.Services;

public interface IRepoManager
{
    string GetRepoRoot(string? startPath = null);
}

public class RepoManager : IRepoManager
{
    public const string RepoRootMarkerFile = "game.yaml";

    public string GetRepoRoot(string? startPath = null)
    {
        var probe = string.IsNullOrWhiteSpace(startPath)
            ? Directory.GetCurrentDirectory()
            : Path.GetFullPath(startPath);

        if (File.Exists(probe))
            probe = Path.GetDirectoryName(probe) ?? probe;

        if (!Directory.Exists(probe))
            throw new DirectoryNotFoundException($"Directory does not exist: '{probe}'.");

        var dir = new DirectoryInfo(probe);

        while (dir != null)
        {
            if (File.Exists(Path.Combine(dir.FullName, RepoRootMarkerFile)))
            {
                return dir.FullName;
            }

            dir = dir.Parent;
        }

        throw new Exception($"Repo root not found. Expected parent directory with file {RepoRootMarkerFile}");
    }
}
