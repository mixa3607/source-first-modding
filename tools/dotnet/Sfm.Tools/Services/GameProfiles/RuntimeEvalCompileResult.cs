using JetBrains.Annotations;

namespace Sfm.Tools.Services.GameProfiles;

/// <summary>
/// Result of compiling a C# snippet or script against the target game's runtime assemblies.
/// </summary>
[UsedImplicitly(ImplicitUseTargetFlags.WithMembers)]
public sealed record RuntimeEvalCompileResult(
    bool Ok,
    string? AssemblyName,
    string? EntryType,
    string? EntryMethod,
    string? AssemblyBase64,
    string? PdbBase64,
    IReadOnlyList<string> Diagnostics);
