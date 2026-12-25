using JetBrains.Annotations;

namespace Sfm.Tools.Services.Unity.Plugins;

[UsedImplicitly(ImplicitUseTargetFlags.WithMembers)]
public sealed class PluginFileEntry
{
    public string Url { get; set; } = "";
    public string Sha256 { get; set; } = "";
    public string Dest { get; set; } = "";
}

[UsedImplicitly(ImplicitUseTargetFlags.WithMembers)]
public sealed class PluginExtractMapping
{
    public string From { get; set; } = "";
    public string To { get; set; } = "";
}

[UsedImplicitly(ImplicitUseTargetFlags.WithMembers)]
public sealed class PluginArchiveEntry
{
    public string Url { get; set; } = "";
    public string Sha256 { get; set; } = "";
    public List<PluginExtractMapping>? Extract { get; set; } = [];
}

[UsedImplicitly(ImplicitUseTargetFlags.WithMembers)]
public sealed class PluginGitSource
{
    public string Url { get; set; } = "";
    public string Commit { get; set; } = "";
    public List<PluginExtractMapping>? Paths { get; set; } = [];
}

[UsedImplicitly(ImplicitUseTargetFlags.WithMembers)]
public sealed class UnityPluginSpec
{
    public string Name { get; set; } = "";
    public string Version { get; set; } = "";
    public string? Source { get; set; }
    public List<PluginFileEntry>? Files { get; set; }
    public List<PluginArchiveEntry>? Archives { get; set; }
    public PluginGitSource? Git { get; set; }
    public List<string>? Patches { get; set; }
}

[UsedImplicitly(ImplicitUseTargetFlags.WithMembers)]
public sealed class UnityPluginsManifest
{
    public List<UnityPluginSpec>? Plugins { get; set; } = [];
}

[UsedImplicitly(ImplicitUseTargetFlags.WithMembers)]
public sealed record UnityPluginFetchItemResult(
    string Name,
    string Version,
    string Status,
    string InstallDir,
    int FileCount);

[UsedImplicitly(ImplicitUseTargetFlags.WithMembers)]
public sealed record UnityPluginFetchResult(
    string InstallRoot,
    List<UnityPluginFetchItemResult> Plugins);
