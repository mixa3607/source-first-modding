using JetBrains.Annotations;

namespace Sfm.Tools.Services.Polish.Verification;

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

[UsedImplicitly(ImplicitUseTargetFlags.WithMembers)]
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
