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
        var (repoRootPath, fullProfileDirPath, profileGameFilesPath, exeName) = ResolveProfilePaths(profileDirPath);
        var manifest = _profileLoader.Load(repoRootPath, fullProfileDirPath);

        _logger.LogInformation("Check running game");
        var pid = _game.GetPidOfGame(profileGameFilesPath, exeName);
        if (pid is not null)
        {
            _logger.LogError("Game is already running: PID={ProcessId}", pid);
            WriteResult(new ProfileCommandResult(ProfileCommandStatus.AlreadyRunning, pid), outputPath);
            return 1;
        }

        _logger.LogInformation("Prepare profile game files");
        var diff = _profileFiles.Prepare(repoRootPath, manifest, profileGameFilesPath);
        WriteResult(new ProfileCommandResult(ProfileCommandStatus.Synced, null, diff), outputPath);
        return 0;
    }

    public int RunProfile(string profileDirPath, string outputPath)
    {
        var (repoRootPath, fullProfileDirPath, profileGameFilesPath, exeName) = ResolveProfilePaths(profileDirPath);
        var manifest = _profileLoader.Load(repoRootPath, fullProfileDirPath);

        _logger.LogInformation("Check running game");
        var pid = _game.GetPidOfGame(profileGameFilesPath, exeName);
        if (pid is not null)
        {
            _logger.LogError("Game is already running: PID={ProcessId}", pid);
            WriteResult(new ProfileCommandResult(ProfileCommandStatus.AlreadyRunning, pid), outputPath);
            return 1;
        }

        _logger.LogInformation("Prepare profile game files");
        var diff = _profileFiles.Prepare(repoRootPath, manifest, profileGameFilesPath);

        _logger.LogInformation("Launch game");
        var processId = _game.RunGameFromDir(profileGameFilesPath, exeName);
        _logger.LogInformation("Game started: PID={ProcessId}", processId);
        WriteResult(new ProfileCommandResult(ProfileCommandStatus.Started, processId, diff), outputPath);
        return 0;
    }

    public int StopProfile(string profileDirPath, string outputPath)
    {
        var (_, fullProfileDirPath, profileGameFilesPath, exeName) = ResolveProfilePaths(profileDirPath);
        EnsureProfileManifestExists(fullProfileDirPath);

        _logger.LogInformation("Stop running game");
        var pid = _game.StopGameFromDir(profileGameFilesPath, exeName);
        if (pid is null)
        {
            _logger.LogInformation("Game is not running");
            WriteResult(new ProfileCommandResult(ProfileCommandStatus.NotRunning, null), outputPath);
            return 0;
        }

        _logger.LogInformation("Game stopped: PID={ProcessId}", pid);
        WriteResult(new ProfileCommandResult(ProfileCommandStatus.Stopped, pid), outputPath);
        return 0;
    }

    public int StatusProfile(string profileDirPath, string outputPath)
    {
        var (_, fullProfileDirPath, profileGameFilesPath, exeName) = ResolveProfilePaths(profileDirPath);
        EnsureProfileManifestExists(fullProfileDirPath);

        _logger.LogInformation("Check running game");
        var pid = _game.GetPidOfGame(profileGameFilesPath, exeName);
        var status = pid is null ? ProfileCommandStatus.NotRunning : ProfileCommandStatus.Running;
        WriteResult(new ProfileCommandResult(status, pid), outputPath);
        return 0;
    }

    private (string RepoRootPath, string ProfileDirPath, string ProfileGameFilesPath, string ExeName) ResolveProfilePaths(
        string profileDirPath)
    {
        profileDirPath = Path.GetFullPath(profileDirPath);
        var repoRootPath = _repos.GetRepoRoot(profileDirPath);
        var profileGameFilesPath = Path.Combine(profileDirPath, ".run");

        _profileFiles.CheckProfile(repoRootPath, profileDirPath);
        var exeName = LoadGameExeName(repoRootPath);
        _logger.LogInformation("Profile: {Profile}", profileDirPath);
        return (repoRootPath, profileDirPath, profileGameFilesPath, exeName);
    }

    private string LoadGameExeName(string repoRootPath)
    {
        var config = _configService.Load(repoRootPath, new ConfigLoadOptions(Tool: "profile"));
        var exeName = config.Bind<string>("game.exeName");
        if (string.IsNullOrWhiteSpace(exeName))
        {
            throw new ConfigQueryException("Configuration key 'game.exeName' must not be empty.");
        }

        return exeName;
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
        var yaml = _serializer.Serialize(result, SerializationFormat.Yaml);
        _files.Write(yaml, outputPath, overrideOutput: true);
    }
}
