using JetBrains.Annotations;

namespace Sfm.Tools.Services.Unity.Addressables;

[UsedImplicitly(ImplicitUseTargetFlags.WithMembers)]
public sealed record UnityAddressablesEntry(
    string Group,
    string AssetPath,
    string Address,
    List<string> Labels);

[UsedImplicitly(ImplicitUseTargetFlags.WithMembers)]
public sealed record UnityAddressablesGroup(
    string Name,
    string BundleMode,
    int DistinctBundleCount);

[UsedImplicitly(ImplicitUseTargetFlags.WithMembers)]
public sealed record UnityAddressablesManifest(
    string? LocalizationSettingsPath,
    List<UnityAddressablesEntry> Entries,
    List<UnityAddressablesGroup> Groups);

public sealed record AddressablesCatalogResolution(
    UnityAddressablesManifest Manifest,
    Dictionary<string, string> CatalogToNewGuid,
    int AudioFallbackMatches,
    int UnmatchedEntries,
    List<string> UnmatchedSamples);
