namespace Sfm.Tools.Commands.Unity;

internal sealed record UnityLogError(string Code, int Count, List<string> Samples);

internal sealed record UnityLogParseResult(
    string LogPath,
    int TotalErrors,
    int TotalWarnings,
    List<UnityLogError> ErrorsByCode);
