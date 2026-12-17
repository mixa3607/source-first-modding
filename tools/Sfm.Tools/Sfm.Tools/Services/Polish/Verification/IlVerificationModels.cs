namespace Sfm.Tools.Services.Polish.Verification;

// ReSharper disable NotAccessedPositionalProperty.Global
public sealed record AuthorizedParameterRename(
    string ContainingTypeFullName,
    string MethodName,
    int ParameterCount,
    int ParameterOrdinal,
    string OldName,
    string NewName);

public sealed record AuthorizedLiftedLocalRename(
    string EnclosingTypeFullName,
    string OldName,
    string NewName);

public sealed record AuthorizedPrivateMemberRename(
    string ContainingTypeFullName,
    string Kind,
    string OldName,
    string NewName,
    int? ParameterCount,
    int? GenericArity);

public sealed record IlDiffEntry(
    string TypeName,
    string? MemberName,
    string Category,
    int? InstructionIndex,
    string Before,
    string After);

public sealed record IlVerificationResult(
    bool Passed,
    List<string> CompileErrors,
    List<IlDiffEntry> Diffs,
    int CheckedTypes,
    int CheckedMethods,
    int CheckedInstructions);
// ReSharper restore NotAccessedPositionalProperty.Global
