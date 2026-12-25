using Microsoft.Extensions.Logging;
using Sfm.Common.Services;
using Sfm.Common.Services.Config;
using Sfm.Tools.Services.GameProfiles;
using Sfm.Common.Services.Serialization;
using Sfm.Common.CommandLine;

namespace Sfm.Tools.Commands.GameProfiles;

internal sealed class CommandHandlers(
    RepoConfigService configService,
    CommandFileManager files,
    SerializationService serializer,
    ProfileLoader profileLoader,
    ProfileFiles profileFiles,
    GameProcess game,
    RuntimeEvalCompiler evalCompiler,
    ILogger<CommandHandlers> logger)
{
    private readonly RepoConfigService _configService = configService;
    private readonly CommandFileManager _files = files;
    private readonly SerializationService _serializer = serializer;
    private readonly ProfileLoader _profileLoader = profileLoader;
    private readonly ProfileFiles _profileFiles = profileFiles;
    private readonly GameProcess _game = game;
    private readonly RuntimeEvalCompiler _evalCompiler = evalCompiler;
    private readonly ILogger<CommandHandlers> _logger = logger;

    public int SyncProfile(string profileDirPath, string outputPath) =>
        CommandExecution.Run(_logger, "Profile sync", () =>
        {
            if (!TryPrepareProfile(profileDirPath, outputPath, out var profileGameFilesPath, out _, out var diff))
                return 1;

            WriteResult(new ProfileCommandResult(ProfileCommandStatus.Synced, null, profileGameFilesPath, diff), outputPath);
            return 0;
        });

    public int RunProfile(string profileDirPath, string outputPath) =>
        CommandExecution.Run(_logger, "Profile run", () =>
        {
            if (!TryPrepareProfile(profileDirPath, outputPath, out var profileGameFilesPath, out var exeName, out var diff))
                return 1;

            _logger.LogInformation("Launch game");
            var processId = _game.RunGameFromDir(profileGameFilesPath, exeName);
            _logger.LogInformation("Game started: PID={ProcessId}", processId);
            WriteResult(new ProfileCommandResult(ProfileCommandStatus.Started, processId, profileGameFilesPath, diff), outputPath);
            return 0;
        });

    public int StopProfile(string profileDirPath, string outputPath) =>
        CommandExecution.Run(_logger, "Profile stop", () =>
        {
            var (_, fullProfileDirPath, profileGameFilesPath, exeName, _) = ResolveProfilePaths(profileDirPath);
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
        });

    public int StatusProfile(string profileDirPath, string outputPath) =>
        CommandExecution.Run(_logger, "Profile status", () =>
        {
            var (_, fullProfileDirPath, profileGameFilesPath, exeName, _) = ResolveProfilePaths(profileDirPath);
            EnsureProfileManifestExists(fullProfileDirPath);

            _logger.LogInformation("Check running game");
            var pid = _game.GetPidOfGame(profileGameFilesPath, exeName);
            var status = pid is null ? ProfileCommandStatus.NotRunning : ProfileCommandStatus.Running;
            WriteResult(new ProfileCommandResult(status, pid, profileGameFilesPath), outputPath);
            return 0;
        });

    public int CompileEval(string scriptFilePath, string? repoRootPath, string outputPath) =>
        CommandExecution.Run(_logger, "Profile compile-eval", () =>
        {
            var result = _evalCompiler.CompileFile(scriptFilePath, repoRootPath);
            CommandExecution.WriteJson(_files, _serializer, result, outputPath, overrideOutput: true);
            return 0;
        });

    private bool TryPrepareProfile(
        string profileDirPath,
        string outputPath,
        out string profileGameFilesPath,
        out string exeName,
        out ProfilePrepareDiff? diff)
    {
        var (repoRootPath, fullProfileDirPath, gameFilesPath, resolvedExeName, unityProjectLocalDir) = ResolveProfilePaths(profileDirPath);
        profileGameFilesPath = gameFilesPath;
        exeName = resolvedExeName;

        var manifest = _profileLoader.Load(repoRootPath, fullProfileDirPath);

        _logger.LogInformation("Check running game");
        var pid = _game.GetPidOfGame(profileGameFilesPath, exeName);
        if (pid is not null)
        {
            _logger.LogError("Game is already running: PID={ProcessId}", pid);
            WriteResult(new ProfileCommandResult(ProfileCommandStatus.AlreadyRunning, pid, profileGameFilesPath), outputPath);
            diff = null;
            return false;
        }

        _logger.LogInformation("Prepare profile game files");
        diff = _profileFiles.Prepare(repoRootPath, manifest, profileGameFilesPath, unityProjectLocalDir);
        return true;
    }

    private (string RepoRootPath, string ProfileDirPath, string ProfileGameFilesPath, string ExeName, string? UnityProjectLocalDir) ResolveProfilePaths(
        string profileDirPath)
    {
        profileDirPath = Path.GetFullPath(profileDirPath);
        var repoRootPath = _configService.FindRepoRoot(profileDirPath);

        _profileFiles.CheckProfile(repoRootPath, profileDirPath);
        var (exeName, localProfilesDir, unityProjectLocalDir) = LoadProfileConfig(repoRootPath);
        var profileGameFilesPath = ResolveRunDirectory(repoRootPath, profileDirPath, localProfilesDir);
        _logger.LogInformation("Profile: {Profile}", profileDirPath);
        _logger.LogInformation("Run directory: {RunDir}", profileGameFilesPath);
        return (repoRootPath, profileDirPath, profileGameFilesPath, exeName, unityProjectLocalDir);
    }

    private (string ExeName, string? LocalProfilesDir, string? UnityProjectLocalDir) LoadProfileConfig(string repoRootPath)
    {
        var config = _configService.Load(repoRootPath);
        var exeName = config.Bind<string>("game.exeName");
        if (string.IsNullOrWhiteSpace(exeName))
        {
            throw new ConfigQueryException("Configuration key 'game.exeName' must not be empty.");
        }

        string? localProfilesDir = null;
        if (config.TryBind<string>("profiles.localDir", out var rawLocalDir))
        {
            if (string.IsNullOrWhiteSpace(rawLocalDir))
            {
                throw new ConfigQueryException("Configuration key 'profiles.localDir' must not be empty.");
            }

            localProfilesDir = config.ResolvePath(rawLocalDir);
        }

        string? unityProjectLocalDir = null;
        if (config.TryBind<string>("unityProject.localDir", out var rawUnityDir) &&
            !string.IsNullOrWhiteSpace(rawUnityDir))
        {
            unityProjectLocalDir = config.ResolvePath(rawUnityDir);
        }

        return (exeName, localProfilesDir, unityProjectLocalDir);
    }

    private static string ResolveRunDirectory(string repoRootPath, string profileDirPath, string? localProfilesDir)
    {
        if (localProfilesDir is null)
        {
            return Path.Combine(profileDirPath, ".run");
        }

        if (PathSafety.PathsOverlap(localProfilesDir, repoRootPath))
        {
            throw new IOException(
                $"Configuration key 'profiles.localDir' must be outside the repository and must not contain it: {localProfilesDir}");
        }

        if (!PathSafety.TryGetRelativeUnixPath(repoRootPath, profileDirPath, out var relativeProfilePath))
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

    private void WriteResult(ProfileCommandResult result, string outputPath) =>
        CommandExecution.WriteJson(_files, _serializer, result, outputPath, overrideOutput: true);
}
