using Microsoft.Extensions.Logging;
using Sfm.Tools.Services;
using Sfm.Tools.Services.Serialization;

namespace Sfm.Tools.Utils.CommandLine;

internal static class CommandExecution
{
    public static void WriteJson(
        ICommandFileManager files,
        ISerializationService serializer,
        object value,
        string outputPath = "-",
        bool overrideOutput = false) =>
        files.Write(serializer.Serialize(value), outputPath, overrideOutput);

    public static int Run(ILogger logger, string operationLabel, Func<int> action)
    {
        try
        {
            return action();
        }
        catch (Exception error)
        {
            logger.LogError(error, "{Operation} failed: {Error}", operationLabel, error.Message);
            return 2;
        }
    }

    public static async Task<int> RunAsync(ILogger logger, string operationLabel, Func<Task<int>> action)
    {
        try
        {
            return await action();
        }
        catch (Exception error)
        {
            logger.LogError(error, "{Operation} failed: {Error}", operationLabel, error.Message);
            return 2;
        }
    }

    public static int RunJson<T>(
        ILogger logger,
        ICommandFileManager files,
        ISerializationService serializer,
        string operationLabel,
        Func<T> action,
        Func<T, int>? getExitCode = null,
        string outputPath = "-",
        bool overrideOutput = false)
        where T : notnull =>
        Run(logger, operationLabel, () =>
        {
            var result = action();
            WriteJson(files, serializer, result, outputPath, overrideOutput);
            return getExitCode?.Invoke(result) ?? 0;
        });

    public static Task<int> RunJsonAsync<T>(
        ILogger logger,
        ICommandFileManager files,
        ISerializationService serializer,
        string operationLabel,
        Func<Task<T>> action,
        Func<T, int>? getExitCode = null,
        string outputPath = "-",
        bool overrideOutput = false)
        where T : notnull =>
        RunAsync(logger, operationLabel, async () =>
        {
            var result = await action();
            WriteJson(files, serializer, result, outputPath, overrideOutput);
            return getExitCode?.Invoke(result) ?? 0;
        });
}
