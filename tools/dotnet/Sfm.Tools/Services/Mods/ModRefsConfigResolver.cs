using Microsoft.Extensions.Logging;
using Sfm.Common.Services.Config;

namespace Sfm.Tools.Services.Mods;

internal sealed record ModRefsContext(
    string RepoRoot,
    ModGameConfig Game,
    string Backend,
    string TargetFramework,
    string PackageId,
    string GameDllsDir,
    string BepInExCoreDir,
    string PolishPlansDir);

internal readonly record struct InputAssembly(string Path, bool IsGame);

internal static class ModRefsConfigResolver
{
    public const string DefaultModRelativeDir = "mods/mixa3607--SfmMods";
    public const string DefaultRefsSubdir = "refs";

    private static readonly HashSet<string> MonoBclExact = new(StringComparer.OrdinalIgnoreCase)
    {
        "mscorlib",
        "netstandard",
        "System",
        "Microsoft.CSharp",
        "Microsoft.VisualBasic",
        "Microsoft.Win32.Primitives",
    };

    private static readonly string[] MonoBclPrefixes =
    [
        "System.",
        "Mono.",
    ];

    private static readonly HashSet<string> BepInExCoreWhitelist = new(StringComparer.OrdinalIgnoreCase)
    {
        "0Harmony",
        "AssetRipper.Primitives",
        "BepInEx.Core",
        "BepInEx.Preloader.Core",
        "BepInEx.Unity.Common",
        "BepInEx.Unity.Mono",
        "BepInEx.Unity.IL2CPP",
        "Il2CppInterop.Common",
        "Il2CppInterop.Runtime",
        "Il2CppInterop.HarmonySupport",
        "Mono.Cecil",
        "Mono.Cecil.Rocks",
        "MonoMod.RuntimeDetour",
        "MonoMod.Utils",
        "SemanticVersioning",
    };

    public static ModRefsContext ResolveContext(RepoConfigService configService, string? repoRootOrStartPath)
    {
        var resolved = configService.Load(repoRootOrStartPath);
        var repoRoot = resolved.RepoRoot;
        var game = resolved.Bind<ModGameConfig>("game");
        resolved.TryBind<ModDatasetsConfig>("datasets", out var datasets);

        var backend = ValidateBackend(game.ScriptingBackend);
        var tfm = backend == "mono" ? "netstandard2.1" : "net6.0";
        var packageId = ModRefsNupkgBuilder.BuildPackageId(game.Name, repoRoot);

        var gameDllsDir = ResolveGameDllsDir(resolved, datasets, backend);
        var bepInExCoreDir = Path.Combine(repoRoot, "extracted", "bepinex-libs", "output", "core");
        var polishPlansDir = Path.Combine(repoRoot, "extracted", "polished-cs", "plans");

        return new ModRefsContext(
            RepoRoot: repoRoot,
            Game: game,
            Backend: backend,
            TargetFramework: tfm,
            PackageId: packageId,
            GameDllsDir: gameDllsDir,
            BepInExCoreDir: bepInExCoreDir,
            PolishPlansDir: polishPlansDir);
    }

    public static List<InputAssembly> CollectInputAssemblies(ModRefsContext context, ILogger logger)
    {
        if (!Directory.Exists(context.GameDllsDir))
            throw new DirectoryNotFoundException($"Game assembly directory not found: '{context.GameDllsDir}'.");

        if (!Directory.Exists(context.BepInExCoreDir))
        {
            throw new DirectoryNotFoundException(
                $"BepInEx core directory not found: '{context.BepInExCoreDir}'. Run './extracted/bepinex-libs/extract.sh' first.");
        }

        var inputs = new List<InputAssembly>();
        var seenFileNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        // BepInEx core takes precedence over game Managed/ copies (matching runtime loader order).
        foreach (var dll in Directory.GetFiles(context.BepInExCoreDir, "*.dll").OrderBy(p => p, StringComparer.OrdinalIgnoreCase))
        {
            var stem = Path.GetFileNameWithoutExtension(dll);
            if (!BepInExCoreWhitelist.Contains(stem))
                continue;

            var fileName = Path.GetFileName(dll);
            if (seenFileNames.Add(fileName))
                inputs.Add(new InputAssembly(dll, IsGame: false));
        }

        foreach (var dll in Directory.GetFiles(context.GameDllsDir, "*.dll").OrderBy(p => p, StringComparer.OrdinalIgnoreCase))
        {
            var stem = Path.GetFileNameWithoutExtension(dll);
            if (context.Backend == "mono" && IsMonoBcl(stem))
                continue;

            var fileName = Path.GetFileName(dll);
            if (!seenFileNames.Add(fileName))
            {
                logger.LogWarning(
                    "Skipping game assembly '{FileName}' because BepInEx core already provides it",
                    fileName);
                continue;
            }

            inputs.Add(new InputAssembly(dll, IsGame: true));
        }

        return inputs;
    }

    private static string ValidateBackend(string? configuredBackend)
    {
        if (string.IsNullOrWhiteSpace(configuredBackend))
            throw new ConfigUsageException("game.scriptingBackend must be set in game.yaml (expected 'il2cpp' or 'mono').");

        var normalized = configuredBackend.Trim().ToLowerInvariant();
        if (normalized is "mono" or "il2cpp")
            return normalized;

        throw new ConfigUsageException(
            $"Unsupported game.scriptingBackend '{configuredBackend}' (expected 'il2cpp' or 'mono').");
    }

    private static string ResolveGameDllsDir(ResolvedConfig resolved, ModDatasetsConfig? datasets, string backend)
    {
        if (backend == "mono")
        {
            if (string.IsNullOrWhiteSpace(datasets?.ManagedDir))
                throw new ConfigUsageException("datasets.managedDir must be configured in game.yaml for Mono games.");

            return resolved.ResolvePath(datasets.ManagedDir);
        }

        return Path.Combine(resolved.RepoRoot, "extracted", "bepinex-libs", "output", "interop");
    }

    private static bool IsMonoBcl(string assemblyName)
    {
        if (MonoBclExact.Contains(assemblyName))
            return true;

        foreach (var prefix in MonoBclPrefixes)
        {
            if (assemblyName.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                return true;
        }

        return false;
    }
}
