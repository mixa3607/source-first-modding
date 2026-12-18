using AssetRipper.Export.Configuration;
using AssetRipper.Export.UnityProjects;
using AssetRipper.Export.UnityProjects.Project;
using AssetRipper.Export.UnityProjects.Scripts;
using AssetRipper.Import.Structure.Assembly;
using AssetRipper.IO.Files;
using AssetRipper.Primitives;
using AssetRipper.Processing;
using AssetRipper.SourceGenerated;
using AssetRipper.SourceGenerated.Classes.ClassID_114;
using AssetRipper.SourceGenerated.Classes.ClassID_115;
using AssetRipper.SourceGenerated.Classes.ClassID_213;
using AssetRipper.SourceGenerated.Extensions;
using Microsoft.Extensions.Logging;

namespace Sfm.AssetRipper.Pipeline.Modifiers.Upm;

/// <summary>
/// Resolves Unity UPM package assemblies at export time: omits redundant UPM DLLs from
/// <c>Assets/Plugins/</c>, rewrites <c>m_Script</c> pointers to the package's real
/// <c>.cs.meta</c> GUIDs, and emits the matching dependencies (plus <c>com.unity.2d.sprite</c>)
/// into <c>Packages/manifest.json</c>.
/// </summary>
internal sealed class UpmPackageModifier(ILogger<UpmPackageModifier> logger) : IRipperPipelineModifier
{
    private const string SpritePackageName = "com.unity.2d.sprite";
    private const string SpritePackageVersion = "1.0.0";
    private static readonly long MonoScriptFileId = ExportIdHandler.GetMainExportID((int)ClassIDType.MonoScript);

    private static readonly HashSet<string> KnownRuntimeShimAssemblies = new(StringComparer.OrdinalIgnoreCase)
    {
        "__Generated",
        "System.Runtime.CompilerServices.Unsafe",
    };

    private readonly ILogger<UpmPackageModifier> _logger = logger;
    private readonly HashSet<string> _skippedAssemblies = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, MetaPtr> _scriptPointers = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, string> _manifestPackages = new(StringComparer.OrdinalIgnoreCase);
    private UpmCatalog? _catalog;

    public string Name => "upm-packages";

    public bool IsEnabled(RipperPipelineContext context) =>
        !string.IsNullOrWhiteSpace(context.Options.UnityProjectDir);

    public void OnExportStarting(RipperPipelineContext context)
    {
        var scanned = context.Options.PackageSourceDirs.Length > 0
            ? PackageSourceScanner.ScanDirectories(context.Options.PackageSourceDirs, _logger)
            : null;
        _catalog = UpmCatalog.Load(scanned);

        ScriptExporter.CustomAssemblyExportTypeResolver = ResolveAssemblyExportType;
        ScriptExporter.CustomScriptPointerResolver = ResolveScriptPointer;
    }

    public void ConfigureProcessors(List<IAssetProcessor> processors, RipperPipelineContext context) =>
        processors.Add(new UpmPlanProcessor(this));

    public void ConfigurePostExporters(List<IPostExporter> postExporters, RipperPipelineContext context) =>
        postExporters.Replace<PackageManifestPostExporter>(new UpmPackageManifestPostExporter(this));

    public void OnExportFinished()
    {
        ScriptExporter.CustomAssemblyExportTypeResolver = null;
        ScriptExporter.CustomScriptPointerResolver = null;
        _skippedAssemblies.Clear();
        _scriptPointers.Clear();
        _manifestPackages.Clear();
        _catalog = null;
    }

    private AssemblyExportType? ResolveAssemblyExportType(string assemblyName) =>
        _skippedAssemblies.Contains(assemblyName) ? AssemblyExportType.Skip : null;

    private MetaPtr? ResolveScriptPointer(IMonoScript script)
    {
        var asm = script.GetAssemblyNameFixed();
        var key = BuildScriptKey(asm, script.Namespace.String, script.GetNonGenericClassName());
        if (_scriptPointers.TryGetValue(key, out var pointer))
            return pointer;

        // Unreferenced non-UnityEngine.Object MonoScripts in a skipped UPM assembly still pass
        // through ScriptExporter.TryCreateCollection; avoid KeyNotFoundException in ReferenceAssemblyDictionary.
        if (_skippedAssemblies.Contains(asm))
            return new MetaPtr(ScriptHashing.CalculateScriptFileID(script), ScriptHashing.CalculateAssemblyGuid(script), AssetType.Meta);

        return null;
    }

    private static string BuildScriptKey(string assemblyName, string @namespace, string className) =>
        $"{assemblyName}|{UpmCatalog.MakeTypeKey(@namespace, className)}";

    private static bool TryLookupTypeGuid(
        IReadOnlyDictionary<string, UnityGuid> types,
        string @namespace,
        string className,
        out UnityGuid guid)
    {
        if (types.TryGetValue(UpmCatalog.MakeTypeKey(@namespace, className), out guid))
            return true;

        // Handle nested type separator differences ('/' vs '+') and bare nested names.
        if (className.Contains('/'))
        {
            var plusName = className.Replace('/', '+');
            if (types.TryGetValue(UpmCatalog.MakeTypeKey(@namespace, plusName), out guid))
                return true;

            var leaf = className[(className.LastIndexOf('/') + 1)..];
            if (types.TryGetValue(UpmCatalog.MakeTypeKey(@namespace, leaf), out guid))
                return true;
        }
        else if (className.Contains('+'))
        {
            var leaf = className[(className.LastIndexOf('+') + 1)..];
            if (types.TryGetValue(UpmCatalog.MakeTypeKey(@namespace, leaf), out guid))
                return true;
        }

        guid = default;
        return false;
    }

    private sealed class UpmPlanProcessor(UpmPackageModifier owner) : IAssetProcessor
    {
        private readonly UpmPackageModifier _owner = owner;

        public void Process(GameData gameData)
        {
            var catalog = _owner._catalog;
            if (catalog is null || !gameData.AssemblyManager.IsSet)
                return;

            var referenceAssemblies = ReferenceAssemblies.GetReferenceAssemblies(
                gameData.AssemblyManager,
                gameData.ProjectVersion);

            // Only MonoScripts actually referenced by exported MonoBehaviours/ScriptableObjects
            // (m_Script pointers) need a .cs.meta GUID; unreferenced non-UnityEngine.Object types
            // (interfaces, structs, AssemblyInfo, Burst/Mathematics helpers) never appear in YAML.
            var referencedScriptsByAssembly = new Dictionary<string, HashSet<(string Namespace, string ClassName)>>(
                StringComparer.OrdinalIgnoreCase);

            foreach (var behaviour in gameData.GameBundle.FetchAssets().OfType<IMonoBehaviour>())
            {
                var script = behaviour.ScriptP;
                if (script is null)
                    continue;

                var asm = script.GetAssemblyNameFixed();
                if (string.IsNullOrEmpty(asm))
                    continue;

                if (!referencedScriptsByAssembly.TryGetValue(asm, out var set))
                {
                    set = [];
                    referencedScriptsByAssembly[asm] = set;
                }

                set.Add((script.Namespace.String, script.GetNonGenericClassName()));
            }

            var skippedShimCount = 0;
            var remappedAssemblies = 0;
            var remappedScriptTypes = 0;
            var partialAssemblies = 0;

            var plannedAssemblies = new List<(
                string AssemblyName,
                ResolvedUpmAssembly Resolved,
                List<(string Key, MetaPtr Pointer)> ResolvedPointers)>();
            var blockedPackages = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (var assembly in gameData.AssemblyManager.GetAssemblies())
            {
                var asmName = assembly.Name?.Value;
                if (string.IsNullOrWhiteSpace(asmName) ||
                    ReferenceAssemblies.IsPredefinedAssembly(asmName) ||
                    referenceAssemblies.ContainsKey(asmName))
                {
                    continue;
                }

                referencedScriptsByAssembly.TryGetValue(asmName, out var referencedScripts);
                var distinctScripts = referencedScripts is { Count: > 0 }
                    ? referencedScripts.ToList()
                    : [];

                if (KnownRuntimeShimAssemblies.Contains(asmName) && distinctScripts.Count == 0)
                {
                    _owner._skippedAssemblies.Add(asmName);
                    skippedShimCount++;
                    continue;
                }

                if (!catalog.TryResolveAssembly(asmName, gameData.ProjectVersion, out var resolved))
                    continue;

                // Safety invariant: only skip exporting the DLL if 100% of referenced MonoScripts in this
                // assembly resolve to a real package .cs.meta GUID (zero Missing MonoScript risk).
                var resolvedPointers = new List<(string Key, MetaPtr Pointer)>(distinctScripts.Count);
                var missingTypes = new List<string>();

                foreach (var (ns, cls) in distinctScripts)
                {
                    if (TryLookupTypeGuid(resolved.Types, ns, cls, out var guid))
                    {
                        var ptr = new MetaPtr(MonoScriptFileId, guid, AssetType.Meta);
                        resolvedPointers.Add((BuildScriptKey(asmName, ns, cls), ptr));
                    }
                    else
                    {
                        missingTypes.Add(string.IsNullOrEmpty(ns) ? cls : $"{ns}.{cls}");
                    }
                }

                if (missingTypes.Count > 0)
                {
                    partialAssemblies++;
                    blockedPackages.Add(resolved.PackageName);
                    var sample = string.Join(", ", missingTypes.Take(5));
                    var suffix = missingTypes.Count > 5 ? $" (+{missingTypes.Count - 5} more)" : string.Empty;
                    _owner._logger.LogWarning(
                        "Keeping {Assembly}.dll in Plugins/: {Missing}/{Total} referenced MonoScript type(s) not found in UPM package {Package} ({Sample}{Suffix}); pass --package-source with installed packages to remap",
                        asmName,
                        missingTypes.Count,
                        distinctScripts.Count,
                        resolved.PackageName,
                        sample,
                        suffix);
                    continue;
                }

                plannedAssemblies.Add((asmName, resolved, resolvedPointers));
            }

            // Package-level atomicity: if any assembly of package P stayed in Plugins/, keep all sibling
            // assemblies of P in Plugins/ and omit P from Packages/manifest.json to prevent CS0433 conflicts.
            foreach (var (asmName, resolved, resolvedPointers) in plannedAssemblies)
            {
                if (blockedPackages.Contains(resolved.PackageName))
                {
                    partialAssemblies++;
                    _owner._logger.LogWarning(
                        "Keeping {Assembly}.dll in Plugins/: sibling assembly in UPM package {Package} was not fully remapped (avoids CS0433)",
                        asmName,
                        resolved.PackageName);
                    continue;
                }

                _owner._skippedAssemblies.Add(asmName);
                foreach (var (key, ptr) in resolvedPointers)
                    _owner._scriptPointers[key] = ptr;

                // Also register any additional catalog types for this assembly in case non-MonoBehaviour
                // assets reference them directly.
                foreach (var (typeKey, guid) in resolved.Types)
                    _owner._scriptPointers.TryAdd($"{asmName}|{typeKey}", new MetaPtr(MonoScriptFileId, guid, AssetType.Meta));

                _owner._manifestPackages.TryAdd(resolved.PackageName, resolved.PackageVersion);
                remappedAssemblies++;
                remappedScriptTypes += resolvedPointers.Count;
            }

            if (remappedAssemblies > 0 || skippedShimCount > 0 || partialAssemblies > 0)
            {
                _owner._logger.LogInformation(
                    "UPM package resolution: remapped {Assemblies} assembly/assemblies ({Types} MonoScript type(s)) -> {Packages} package(s), omitted {Shims} runtime shim DLL(s), kept {Partial} partially matched assembly/assemblies in Plugins/",
                    remappedAssemblies,
                    remappedScriptTypes,
                    _owner._manifestPackages.Count,
                    skippedShimCount,
                    partialAssemblies);
            }
        }
    }

    private sealed class UpmPackageManifestPostExporter(UpmPackageModifier owner) : IPostExporter
    {
        private readonly UpmPackageModifier _owner = owner;

        public void DoPostExport(GameData gameData, FullConfiguration settings, FileSystem fileSystem)
        {
            var manifest = PackageManifest.CreateDefault(settings.Version);

            if (gameData.GameBundle.FetchAssets().OfType<ISprite>().Any())
                manifest.Dependencies.TryAdd(SpritePackageName, SpritePackageVersion);

            var addedNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var (name, version) in _owner._manifestPackages)
            {
                if (manifest.Dependencies.TryAdd(name, version))
                    addedNames.Add(name);
            }

            foreach (var removed in UpmCatalog.RemoveSupersededPackages(manifest.Dependencies))
            {
                addedNames.Remove(removed);
                _owner._logger.LogInformation(
                    "Omitted {Package} from Packages/manifest.json (superseded by com.unity.ugui 2.0+)",
                    removed);
            }

            // Sort dependencies alphabetically for deterministic manifest.json output.
            var sorted = manifest.Dependencies
                .OrderBy(static kv => kv.Key, StringComparer.Ordinal)
                .ToDictionary(static kv => kv.Key, static kv => kv.Value, StringComparer.Ordinal);
            manifest.Dependencies.Clear();
            foreach (var (k, v) in sorted)
                manifest.Dependencies[k] = v;

            if (addedNames.Count > 0)
            {
                var addedPackages = addedNames
                    .Where(manifest.Dependencies.ContainsKey)
                    .OrderBy(static n => n, StringComparer.Ordinal)
                    .Select(n => $"{n}@{manifest.Dependencies[n]}")
                    .ToList();
                _owner._logger.LogInformation(
                    "Added {Count} UPM package(s) to Packages/manifest.json: {Packages}",
                    addedPackages.Count,
                    string.Join(", ", addedPackages));
            }

            var packagesDirectory = fileSystem.Path.Join(settings.ProjectRootPath, "Packages");
            fileSystem.Directory.Create(packagesDirectory);
            var path = fileSystem.Path.Join(packagesDirectory, "manifest.json");
            using var stream = fileSystem.File.Create(path);
            manifest.Save(stream);
        }
    }
}
