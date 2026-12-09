namespace Sfm.Tools.Services;

public interface IRepoManager
{
    string GetRepoRoot(string nestedPath);
}

public class RepoManager : IRepoManager
{
    public const string RepoRootMarkerFile = "game.yaml";

    public string GetRepoRoot(string nestedPath)
    {
        var dir = new DirectoryInfo(nestedPath);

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
