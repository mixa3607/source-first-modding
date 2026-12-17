using Sfm.Tools.Services.Polish.Verification;

namespace Sfm.Tools.Services.Polish.Planning;

// ReSharper disable NotAccessedPositionalProperty.Global
public sealed record AppliedRenameInfo(
    string ContainingTypeFullName,
    string MethodName,
    string[] ParameterTypes,
    string Kind,
    string OldName,
    string NewName,
    int DeclarationLine,
    int TokenCount,
    int? ParameterOrdinal);
// ReSharper restore NotAccessedPositionalProperty.Global

public sealed class PlanApplicationOutput
{
    public bool Success => ValidationErrors.Count == 0;
    public List<string> ValidationErrors { get; } = [];
    public List<AppliedRenameInfo> AppliedRenames { get; } = [];
    public int AppliedComments { get; set; }
    public string? ModifiedSource { get; set; }
    public List<AuthorizedParameterRename> AuthorizedParameterRenames { get; } = [];
    public List<AuthorizedLiftedLocalRename> AuthorizedLiftedLocalRenames { get; } = [];
    public List<AuthorizedPrivateMemberRename> AuthorizedPrivateMemberRenames { get; } = [];
    public HashSet<string> TargetTypeFullNames { get; } = new(StringComparer.Ordinal);
}
