using Microsoft.Extensions.Logging;
using Sfm.Tools.Commands.GameProfiles.Profile;
using Sfm.Tools.Services;
using Sfm.Tools.Services.Config;
using Sfm.Tools.Services.Serialization;

namespace Sfm.Tools.Commands.GameProfiles;

internal sealed class CommandHandlers(
    IRepoManager repos,
    IRepoConfigService configService,
    ICommandFileManager files,
    ISerializationService serializer,
    ProfileLoader profileLoader,
    ProfileFiles profileFiles,
    GameProcess game,
    ILogger<CommandHandlers> logger)
{
    private readonly IRepoManager _repos = repos;
    private readonly IRepoConfigService _configService = configService;
    private readonly ICommandFileManager _files = files;
    private readonly ISerializationService _serializer = serializer;
    private readonly ProfileLoader _profileLoader = profileLoader;
    private readonly ProfileFiles _profileFiles = profileFiles;
    private readonly GameProcess _game = game;
    private readonly ILogger<CommandHandlers> _logger = logger;

    public int SyncProfile(string profileDirPath, string outputPath)
    {
        try
        {
            var (repoRootPath, fullProfileDirPath, profileGameFilesPath, exeName) = ResolveProfilePaths(profileDirPath);
            var manifest = _profileLoader.Load(repoRootPath, fullProfileDirPath);

            _logger.LogInformation("Check running game");
            var pid = _game.GetPidOfGame(profileGameFilesPath, exeName);
            if (pid is not null)
            {
                _logger.LogError("Game is already running: PID={ProcessId}", pid);
                WriteResult(new ProfileCommandResult(ProfileCommandStatus.AlreadyRunning, pid, profileGameFilesPath), outputPath);
                return 1;
            }

            _logger.LogInformation("Prepare profile game files");
            var diff = _profileFiles.Prepare(repoRootPath, manifest, profileGameFilesPath);
            WriteResult(new ProfileCommandResult(ProfileCommandStatus.Synced, null, profileGameFilesPath, diff), outputPath);
            return 0;
        }
        catch (Exception error)
        {
            _logger.LogError("Profile sync failed: {Error}", error.Message);
            return 2;
        }
    }

    public int RunProfile(string profileDirPath, string outputPath)
    {
        try
        {
            var (repoRootPath, fullProfileDirPath, profileGameFilesPath, exeName) = ResolveProfilePaths(profileDirPath);
            var manifest = _profileLoader.Load(repoRootPath, fullProfileDirPath);

            _logger.LogInformation("Check running game");
            var pid = _game.GetPidOfGame(profileGameFilesPath, exeName);
            if (pid is not null)
            {
                _logger.LogError("Game is already running: PID={ProcessId}", pid);
                WriteResult(new ProfileCommandResult(ProfileCommandStatus.AlreadyRunning, pid, profileGameFilesPath), outputPath);
                return 1;
            }

            _logger.LogInformation("Prepare profile game files");
            var diff = _profileFiles.Prepare(repoRootPath, manifest, profileGameFilesPath);

            _logger.LogInformation("Launch game");
            var processId = _game.RunGameFromDir(profileGameFilesPath, exeName);
            _logger.LogInformation("Game started: PID={ProcessId}", processId);
            WriteResult(new ProfileCommandResult(ProfileCommandStatus.Started, processId, profileGameFilesPath, diff), outputPath);
            return 0;
        }
        catch (Exception error)
        {
            _logger.LogError("Profile run failed: {Error}", error.Message);
            return 2;
        }
    }

    public int StopProfile(string profileDirPath, string outputPath)
    {
        try
        {
            var (_, fullProfileDirPath, profileGameFilesPath, exeName) = ResolveProfilePaths(profileDirPath);
            EnsureProfileManifestExists(fullProfileDirPath);

            _logger.LogInformation("Stop running game");
            var pid = _game.StopGameFromDir(profileGameFilesPath, exeName);
            if (pid is null)
            {
                _logger.LogInformation("Game is not running");
                WriteResult(new ProfileCommandResult(ProfileCommandStatus.NotRunning, null, profileGameFilesPath), outputPath);
                return 0;
            }

            _logger.LogInformation("Game stopped: PID={ProcessId}", pid);
            WriteResult(new ProfileCommandResult(ProfileCommandStatus.Stopped, pid, profileGameFilesPath), outputPath);
            return 0;
        }
        catch (Exception error)
        {
            _logger.LogError("Profile stop failed: {Error}", error.Message);
            return 2;
        }
    }

    public int StatusProfile(string profileDirPath, string outputPath)
    {
        try
        {
            var (_, fullProfileDirPath, profileGameFilesPath, exeName) = ResolveProfilePaths(profileDirPath);
            EnsureProfileManifestExists(fullProfileDirPath);

            _logger.LogInformation("Check running game");
            var pid = _game.GetPidOfGame(profileGameFilesPath, exeName);
            var status = pid is null ? ProfileCommandStatus.NotRunning : ProfileCommandStatus.Running;
            WriteResult(new ProfileCommandResult(status, pid, profileGameFilesPath), outputPath);
            return 0;
        }
        catch (Exception error)
        {
            _logger.LogError("Profile status failed: {Error}", error.Message);
            return 2;
        }
    }

    private (string RepoRootPath, string ProfileDirPath, string ProfileGameFilesPath, string ExeName) ResolveProfilePaths(
        string profileDirPath)
    {
        profileDirPath = Path.GetFullPath(profileDirPath);
        var repoRootPath = _repos.GetRepoRoot(profileDirPath);

        _profileFiles.CheckProfile(repoRootPath, profileDirPath);
        var (exeName, localProfilesDir) = LoadProfileConfig(repoRootPath);
        var profileGameFilesPath = ResolveRunDirectory(repoRootPath, profileDirPath, localProfilesDir);
        _logger.LogInformation("Profile: {Profile}", profileDirPath);
        _logger.LogInformation("Run directory: {RunDir}", profileGameFilesPath);
        return (repoRootPath, profileDirPath, profileGameFilesPath, exeName);
    }

    private (string ExeName, string? LocalProfilesDir) LoadProfileConfig(string repoRootPath)
    {
        var config = _configService.Load(repoRootPath);
        var exeName = config.Bind<string>("game.exeName");
        if (string.IsNullOrWhiteSpace(exeName))
        {
            throw new ConfigQueryException("Configuration key 'game.exeName' must not be empty.");
        }

        string? localProfilesDir = null;
        if (config.TrySelect("profiles.localDir", out var localDirNode) && localDirNode is not null)
        {
            var rawLocalDir = config.Bind<string>("profiles.localDir");
            if (string.IsNullOrWhiteSpace(rawLocalDir))
            {
                throw new ConfigQueryException("Configuration key 'profiles.localDir' must not be empty.");
            }

            localProfilesDir = config.ResolvePath(rawLocalDir);
        }

        return (exeName, localProfilesDir);
    }

    private static string ResolveRunDirectory(string repoRootPath, string profileDirPath, string? localProfilesDir)
    {
        if (localProfilesDir is null)
        {
            return Path.Combine(profileDirPath, ".run");
        }

        if (ProfilePaths.Within(localProfilesDir, repoRootPath) || ProfilePaths.Within(repoRootPath, localProfilesDir))
        {
            throw new IOException(
                $"Configuration key 'profiles.localDir' must be outside the repository and must not contain it: {localProfilesDir}");
        }

        ProfilePaths.CheckDirectories(localProfilesDir);

        var relativeProfilePath = Path.GetRelativePath(repoRootPath, profileDirPath).Replace('\\', '/');
        if (relativeProfilePath == "." || relativeProfilePath.StartsWith("..", StringComparison.Ordinal))
        {
            throw new IOException($"Profile must be a subdirectory inside the repository: {profileDirPath}");
        }

        return ProfilePaths.ResolvePath(localProfilesDir, relativeProfilePath);
    }

    private static void EnsureProfileManifestExists(string profileDirPath)
    {
        var manifestPath = Path.Combine(profileDirPath, "profile.yaml");
        if (!File.Exists(manifestPath))
        {
            throw new FileNotFoundException($"Profile manifest not found: {manifestPath}", manifestPath);
        }
    }

    private void WriteResult(ProfileCommandResult result, string outputPath)
    {
        var json = _serializer.Serialize(result);
        _files.Write(json, outputPath, overrideOutput: true);
    }
}
