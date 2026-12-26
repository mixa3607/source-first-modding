namespace Sfm.Tools.Services.GameProfiles;

internal sealed record RuntimeEvalCompileResult(
    bool Ok,
    string? EntryType,
    string? EntryMethod,
    string? AssemblyBase64,
    string? PdbBase64,
    IReadOnlyList<string> Diagnostics);
