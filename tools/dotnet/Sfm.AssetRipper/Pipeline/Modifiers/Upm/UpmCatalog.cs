using System.IO.Compression;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Serialization;
using AssetRipper.Primitives;
using JetBrains.Annotations;

namespace Sfm.AssetRipper.Pipeline.Modifiers.Upm;

internal sealed record ResolvedUpmAssembly(
    string PackageName,
    string PackageVersion,
    IReadOnlyDictionary<string, UnityGuid> Types);

internal sealed class UpmCatalog
{
    private const string EmbeddedResourceName = "Sfm.AssetRipper.upm-catalog.json.gz";

    [UsedImplicitly(ImplicitUseTargetFlags.WithMembers)]
    internal sealed class CatalogDocument
    {
        [JsonPropertyName("packages")]
        public List<CatalogPackage> Packages { get; init; } = [];
    }

    [UsedImplicitly(ImplicitUseTargetFlags.WithMembers)]
    internal sealed class CatalogPackage
    {
        [JsonPropertyName("name")]
        public string Name { get; init; } = string.Empty;

        [JsonPropertyName("version")]
        public string Version { get; init; } = string.Empty;

        [JsonPropertyName("versionsByUnity")]
        public Dictionary<string, string>? VersionsByUnity { get; init; }

        [JsonPropertyName("assemblies")]
        public Dictionary<string, Dictionary<string, string>> Assemblies { get; init; } = new(StringComparer.OrdinalIgnoreCase);

        [JsonIgnore]
        public bool FromPackageSource { get; init; }
    }

    private readonly Dictionary<string, List<CatalogPackage>> _providersByAssembly = new(StringComparer.OrdinalIgnoreCase);

    public int PackageCount { get; private set; }
    public int AssemblyCount => _providersByAssembly.Count;

    public static UpmCatalog Load(IEnumerable<CatalogPackage>? overridePackages = null)
    {
        var catalog = new UpmCatalog();

        using var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream(EmbeddedResourceName)
                           ?? throw new InvalidOperationException($"Missing embedded UPM catalog resource '{EmbeddedResourceName}'.");
        using var gzip = new GZipStream(stream, CompressionMode.Decompress);
        var doc = JsonSerializer.Deserialize<CatalogDocument>(gzip)
                  ?? throw new InvalidDataException("Failed to deserialize embedded UPM catalog.");

        foreach (var pkg in doc.Packages)
            catalog.AddPackage(pkg);

        if (overridePackages is not null)
        {
            foreach (var pkg in overridePackages)
                catalog.AddPackage(pkg);
        }

        return catalog;
    }

    private void AddPackage(CatalogPackage package)
    {
        if (string.IsNullOrWhiteSpace(package.Name) || package.Assemblies.Count == 0)
            return;

        PackageCount++;
        foreach (var assemblyName in package.Assemblies.Keys)
        {
            if (!_providersByAssembly.TryGetValue(assemblyName, out var list))
            {
                list = [];
                _providersByAssembly[assemblyName] = list;
            }

            list.Add(package);
        }
    }

    public bool TryResolveAssembly(string assemblyName, UnityVersion unityVersion, out ResolvedUpmAssembly resolved)
    {
        if (!_providersByAssembly.TryGetValue(assemblyName, out var providers) || providers.Count == 0)
        {
            resolved = null!;
            return false;
        }

        var chosen = ChooseProvider(providers, unityVersion);

        // Merge type maps across all providers of this assembly (preferring --package-source, then chosen provider).
        var mergedTypes = new Dictionary<string, UnityGuid>(StringComparer.OrdinalIgnoreCase);
        foreach (var provider in providers
                     .OrderByDescending(static p => p.FromPackageSource)
                     .ThenByDescending(p => ReferenceEquals(p, chosen)))
        {
            if (!provider.Assemblies.TryGetValue(assemblyName, out var rawTypes))
                continue;

            foreach (var (key, hex) in rawTypes)
            {
                if (!mergedTypes.ContainsKey(key) && hex.Length == 32)
                    mergedTypes[key] = UnityGuid.Parse(hex);
            }
        }

        var manifestVersion = ResolveManifestVersion(chosen, unityVersion);
        resolved = new ResolvedUpmAssembly(
            PackageName: chosen.Name,
            PackageVersion: manifestVersion,
            Types: mergedTypes);
        return true;
    }

    public static string MakeTypeKey(string @namespace, string typeName) => $"{@namespace}|{typeName}";

    public static IReadOnlyList<string> RemoveSupersededPackages(IDictionary<string, string> dependencies)
    {
        var removed = new List<string>();

        // Unity 2023.2+ / Unity 6 bundles TextMeshPro inside com.unity.ugui 2.0+; keeping both triggers CS0433.
        if (dependencies.TryGetValue("com.unity.ugui", out var uguiVersion) &&
            TryParseMajorVersion(uguiVersion, out var major) &&
            major >= 2 &&
            dependencies.Remove("com.unity.textmeshpro"))
        {
            removed.Add("com.unity.textmeshpro");
        }

        return removed;
    }

    private static CatalogPackage ChooseProvider(List<CatalogPackage> providers, UnityVersion unityVersion)
    {
        // Always prefer packages explicitly scanned from --package-source (exact project version).
        var fromSource = providers.FirstOrDefault(static p => p.FromPackageSource);
        if (fromSource is not null)
            return fromSource;

        if (providers.Count == 1)
            return providers[0];

        // Unity 2023.2+ (and Unity 6000+) folds Unity.TextMeshPro into com.unity.ugui 2.0+.
        var isUgui2Era = unityVersion.GreaterThanOrEquals(2023, 2);
        var ugui = providers.FirstOrDefault(static p => p.Name.Equals("com.unity.ugui", StringComparison.OrdinalIgnoreCase));
        var tmp = providers.FirstOrDefault(static p => p.Name.Equals("com.unity.textmeshpro", StringComparison.OrdinalIgnoreCase));
        if (ugui is not null && tmp is not null)
            return isUgui2Era ? ugui : tmp;

        return providers[0];
    }

    private static string ResolveManifestVersion(CatalogPackage package, UnityVersion unityVersion)
    {
        if (package.FromPackageSource && !string.IsNullOrWhiteSpace(package.Version))
            return package.Version;

        if (package.VersionsByUnity is { Count: > 0 })
        {
            var majorKey = unityVersion.Major.ToString(System.Globalization.CultureInfo.InvariantCulture);
            if (package.VersionsByUnity.TryGetValue(majorKey, out var exact))
                return exact;

            // Fall back to the nearest compatible major version not exceeding unityVersion.Major.
            string? best = null;
            var bestMajor = -1;
            foreach (var (key, ver) in package.VersionsByUnity)
            {
                if (int.TryParse(key, out var k) && k <= unityVersion.Major && k > bestMajor)
                {
                    bestMajor = k;
                    best = ver;
                }
            }

            if (best is not null)
                return best;
        }

        return NormalizePrereleaseVersion(package.Version);
    }

    private static string NormalizePrereleaseVersion(string versionText)
    {
        if (string.IsNullOrWhiteSpace(versionText))
            return versionText;

        var dash = versionText.IndexOf('-');
        if (dash <= 0)
            return versionText;

        var core = versionText[..dash];
        if (Version.TryParse(core, out var parsed) && parsed.Major >= 2 && parsed.Minor == 0 && parsed.Build == 0)
            return $"{parsed.Major - 1}.0.0";

        return versionText;
    }

    private static bool TryParseMajorVersion(string versionText, out int major)
    {
        major = 0;
        if (string.IsNullOrWhiteSpace(versionText))
            return false;

        var cut = versionText.IndexOfAny(['-', '+']);
        var core = cut >= 0 ? versionText[..cut] : versionText;
        if (!Version.TryParse(core, out var parsed))
            return false;

        major = parsed.Major;
        return true;
    }
}
