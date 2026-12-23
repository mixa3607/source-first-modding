using System.Text.Json.Serialization;
using JetBrains.Annotations;

namespace Sfm.Tools.Services.Mods;

[UsedImplicitly(ImplicitUseTargetFlags.WithMembers)]
public sealed class ModGameConfig
{
    public string Name { get; init; } = "";
    public string Version { get; init; } = "1.0.0";
    public string DataDir { get; init; } = "";
    public string? ScriptingBackend { get; init; }
}

[UsedImplicitly(ImplicitUseTargetFlags.WithMembers)]
public sealed class ModDatasetsConfig
{
    public string? ManagedDir { get; init; }
    public string? PolishedRoot { get; init; }
}

public sealed record PackRefsOptions(
    string? RepoPath = null,
    string? OutputDir = null,
    bool Clean = false,
    bool Publicize = true,
    bool IncludeXmlDocs = true,
    bool IncludeBepInEx = true);

public sealed record SyncModsOptions(
    string? RepoPath = null,
    string? ModDir = null,
    string? RefsDir = null,
    bool Pack = true,
    string? PackageVersion = null,
    bool Publicize = true,
    bool IncludeXmlDocs = true,
    bool IncludeBepInEx = true);

[UsedImplicitly(ImplicitUseTargetFlags.WithMembers)]
public sealed class PackRefsResult
{
    public required string Command { get; init; }
    public required string Backend { get; init; }
    public required string TargetFramework { get; init; }
    public required string PackageId { get; init; }
    public required string PackageVersion { get; init; }
    public required string PackagePath { get; init; }
    public required string ContentHash { get; init; }
    public required long PackageBytes { get; init; }
    public required int GameAssemblyCount { get; init; }
    public required int BepInExAssemblyCount { get; init; }
    public required long RawAssemblyBytes { get; init; }
    public required long StrippedAssemblyBytes { get; init; }
    public required bool Publicized { get; init; }
    public required int PublicizedTypes { get; init; }
    public required int PublicizedFields { get; init; }
    public required int PublicizedMethods { get; init; }
    public required int StrippedIl2CppFields { get; init; }
    public required int StrippedIl2CppAttributes { get; init; }
    public required int XmlDocFiles { get; init; }
    public required int PolishPlanFiles { get; init; }
    public required int PolishCommentsMatched { get; init; }
    public required int PolishCommentsTotal { get; init; }
    public required List<string> RemovedPackages { get; init; }
}

[UsedImplicitly(ImplicitUseTargetFlags.WithMembers)]
public sealed class SyncModsResult
{
    public required string Command { get; init; }
    public required string Backend { get; init; }
    public required string TargetFramework { get; init; }
    public required string PackageId { get; init; }
    public required string PackageVersion { get; init; }
    public required string GamePropsPath { get; init; }
    public required string RefsDir { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public PackRefsResult? Pack { get; init; }
}
