using System.Text;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging;
using Sfm.Common.CommandLine;
using Sfm.Common.Services;
using Sfm.Common.Services.Config;
using Sfm.Common.Services.Serialization;
using Sfm.Tools.Services.GameProfiles;

namespace Sfm.Tools.Commands.GameProfiles;

internal sealed class CommandHandlers(
    RepoConfigService configService,
    CommandFileManager files,
    SerializationService serializer,
    ProfileLoader profileLoader,
    ProfileFiles profileFiles,
    GameProcess game,
    RuntimeEvalCompiler evalCompiler,
    RuntimeControlClient runtimeClient,
    ILogger<CommandHandlers> logger)
{
    private readonly RepoConfigService _configService = configService;
    private readonly CommandFileManager _files = files;
    private readonly SerializationService _serializer = serializer;
    private readonly ProfileLoader _profileLoader = profileLoader;
    private readonly ProfileFiles _profileFiles = profileFiles;
    private readonly GameProcess _game = game;
    private readonly RuntimeEvalCompiler _evalCompiler = evalCompiler;
    private readonly RuntimeControlClient _runtimeClient = runtimeClient;
    private readonly ILogger<CommandHandlers> _logger = logger;

    public int SyncProfile(string profileDirPath, string outputPath) =>
        CommandExecution.Run(_logger, "Profile sync", () =>
        {
            if (!TryPrepareProfile(profileDirPath, outputPath, out var profileGameFilesPath, out _, out _, out var diff))
                return 1;

            WriteResult(new ProfileCommandResult(ProfileCommandStatus.Synced, null, profileGameFilesPath, diff), outputPath);
            return 0;
        });

    public int RunProfile(string profileDirPath, IReadOnlyList<string>? exeArgsOverride, string outputPath) =>
        CommandExecution.Run(_logger, "Profile run", () =>
        {
            if (exeArgsOverride is not null)
                WslInterop.ValidateWindowsArguments(exeArgsOverride, nameof(exeArgsOverride));

            if (!TryPrepareProfile(profileDirPath, outputPath, out var profileGameFilesPath, out var exeName, out var profileExeArgs, out var diff))
                return 1;

            var effectiveExeArgs = exeArgsOverride ?? profileExeArgs;
            _runtimeClient.DeleteStaleEndpoint(profileGameFilesPath);
            _logger.LogInformation("Launch game (args: {ExeArgs})", effectiveExeArgs.Count == 0 ? "<none>" : WslInterop.JoinWindowsArguments(effectiveExeArgs));
            var processId = _game.RunGameFromDir(profileGameFilesPath, exeName, effectiveExeArgs);
            _logger.LogInformation("Game started: PID={ProcessId}", processId);
            WriteResult(new ProfileCommandResult(ProfileCommandStatus.Started, processId, profileGameFilesPath, diff, ExeArgs: effectiveExeArgs), outputPath);
            return 0;
        });

    public int StopProfile(string profileDirPath, string outputPath) =>
        CommandExecution.Run(_logger, "Profile stop", () =>
        {
            var (_, _, profileGameFilesPath, exeName, _) = ResolveProfilePaths(profileDirPath);

            _logger.LogInformation("Stop running game");
            var pid = _game.StopGameFromDir(profileGameFilesPath, exeName);
            _runtimeClient.DeleteStaleEndpoint(profileGameFilesPath);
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

    public Task<int> StatusProfileAsync(
        string profileDirPath,
        bool includeUnloadedScenes,
        string outputPath,
        CancellationToken ct) =>
        CommandExecution.RunAsync(_logger, "Profile status", async () =>
        {
            var (_, _, profileGameFilesPath, exeName, _) = ResolveProfilePaths(profileDirPath);

            _logger.LogInformation("Check running game");
            var pid = _game.GetPidOfGame(profileGameFilesPath, exeName);
            var status = pid is null ? ProfileCommandStatus.NotRunning : ProfileCommandStatus.Running;
            var runtime = pid is not null
                ? await _runtimeClient.TryGetStatusAsync(profileGameFilesPath, includeUnloadedScenes, pid, ct)
                : null;
            WriteResult(new ProfileCommandResult(status, pid, profileGameFilesPath, Runtime: runtime), outputPath);
            return 0;
        });

    public Task<int> LogsProfileAsync(
        string profileDirPath,
        int limit,
        string level,
        long? sinceId,
        bool raw,
        string outputPath,
        CancellationToken ct) =>
        CommandExecution.RunAsync(_logger, "Profile logs", async () =>
        {
            var (_, _, profileGameFilesPath, _, _) = ResolveProfilePaths(profileDirPath);

            var payload = await _runtimeClient.GetLogsAsync(profileGameFilesPath, limit, level, sinceId, ct);
            if (raw)
            {
                _files.Write(FormatRawLogs(payload), outputPath, overrideOutput: true);
            }
            else
            {
                CommandExecution.WriteJson(_files, _serializer, payload, outputPath, overrideOutput: true);
            }

            return 0;
        });

    public Task<int> ScreenshotProfileAsync(
        string profileDirPath,
        int superSize,
        string? pngOutputPath,
        CancellationToken ct) =>
        CommandExecution.RunAsync(_logger, "Profile screenshot", async () =>
        {
            var (_, _, profileGameFilesPath, _, _) = ResolveProfilePaths(profileDirPath);

            if (string.Equals(pngOutputPath, "-", StringComparison.Ordinal))
                throw new ArgumentException("Screenshot output path cannot be '-' (PNG bytes must be written to a file).");

            var capture = await _runtimeClient.CaptureScreenshotAsync(profileGameFilesPath, superSize, ct);
            var targetPath = string.IsNullOrWhiteSpace(pngOutputPath)
                ? Path.Combine(
                    profileGameFilesPath,
                    "BepInEx",
                    "screenshots",
                    $"screenshot-{DateTime.UtcNow:yyyyMMdd-HHmmss-fff}.png")
                : Path.GetFullPath(pngOutputPath);

            var parentDir = Path.GetDirectoryName(targetPath);
            if (!string.IsNullOrWhiteSpace(parentDir))
                Directory.CreateDirectory(parentDir);

            await File.WriteAllBytesAsync(targetPath, capture.PngBytes, ct);
            var metadata = new ProfileScreenshotResult(targetPath, capture.Width, capture.Height, capture.PngBytes.Length);
            CommandExecution.WriteJson(_files, _serializer, metadata, overrideOutput: true);
            return 0;
        });

    public Task<int> ExecCsProfileAsync(
        string profileDirPath,
        string inputPath,
        string outputPath,
        CancellationToken ct) =>
        CommandExecution.RunAsync(_logger, "Profile exec-cs", async () =>
        {
            var (repoRootPath, _, profileGameFilesPath, _, _) = ResolveProfilePaths(profileDirPath);

            string sourceText;
            string scriptLabel;
            string? sourceFile;
            if (string.Equals(inputPath, "-", StringComparison.Ordinal))
            {
                sourceText = await Console.In.ReadToEndAsync(ct);
                scriptLabel = "<stdin>";
                sourceFile = null;
            }
            else
            {
                var fullScriptPath = Path.GetFullPath(inputPath);
                sourceText = _files.ReadString(fullScriptPath);
                scriptLabel = fullScriptPath;
                sourceFile = fullScriptPath;
            }

            if (string.IsNullOrWhiteSpace(sourceText))
                throw new ArgumentException("C# input is empty. Provide code on stdin or via --input <file.cs>.");

            var compiled = _evalCompiler.CompileSource(sourceText, scriptLabel, repoRootPath);
            if (!compiled.Ok)
            {
                foreach (var diagnostic in compiled.Diagnostics)
                    _logger.LogError("C# compile error: {Diagnostic}", diagnostic);

                CommandExecution.WriteJson(
                    _files,
                    _serializer,
                    new ProfileExecCompileErrorResult(false, compiled.Diagnostics),
                    outputPath,
                    overrideOutput: true);
                return 1;
            }

            var response = await _runtimeClient.ExecuteEvalAsync(profileGameFilesPath, compiled, sourceFile, ct);
            CommandExecution.WriteJson(_files, _serializer, response, outputPath, overrideOutput: true);
            return 0;
        });

    private static string FormatRawLogs(JsonNode payload)
    {
        if (payload is not JsonObject obj || obj["entries"] is not JsonArray entries)
            return string.Empty;

        var sb = new StringBuilder();
        foreach (var item in entries)
        {
            if (item is not JsonObject entry)
                continue;

            if (sb.Length > 0)
                sb.AppendLine();

            var id = entry["id"]?.ToJsonString() ?? "?";
            var ts = entry["timestampUtc"]?.GetValue<string>() ?? "";
            var level = entry["level"]?.GetValue<string>() ?? "";
            var source = entry["source"]?.GetValue<string>() ?? "";
            var msg = entry["message"]?.GetValue<string>() ?? "";
            sb.Append('[').Append(id).Append("] [").Append(ts).Append("] [").Append(level).Append("] [").Append(source).Append("] ").Append(msg);
        }

        return sb.ToString();
    }

    private bool TryPrepareProfile(
        string profileDirPath,
        string outputPath,
        out string profileGameFilesPath,
        out string exeName,
        out IReadOnlyList<string> exeArgs,
        out ProfilePrepareDiff? diff)
    {
        var (repoRootPath, fullProfileDirPath, gameFilesPath, resolvedExeName, unityProjectLocalDir) = ResolveProfilePaths(profileDirPath);
        profileGameFilesPath = gameFilesPath;
        exeName = resolvedExeName;

        var manifest = _profileLoader.Load(repoRootPath, fullProfileDirPath);
        exeArgs = manifest.ExeArgs;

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
        EnsureProfileManifestExists(profileDirPath);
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
