using System.IO.Compression;
using System.Security;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using AsmResolver;
using AsmResolver.DotNet;
using AsmResolver.DotNet.Builder;
using AsmResolver.DotNet.Signatures;
using AsmResolver.PE.Builder;
using Microsoft.Extensions.Logging;
using Sfm.Common.Services;
using Sfm.Common.Services.Config;

namespace Sfm.Tools.Services.Mods;

public sealed partial class ModRefsService(
    ILogger<ModRefsService> logger,
    RepoConfigService configService)
{
    public const string DefaultModRelativeDir = "mods/mixa3607--SfmMods";
    private const string DefaultRefsSubdir = "refs";
    private const string GamePropsRelativePath = "src/Build/Game.props";

    private static readonly DateTimeOffset DeterministicTimestamp = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

    private static readonly HashSet<string> MonoBclExact = new(StringComparer.OrdinalIgnoreCase)
    {
        "mscorlib",
        "netstandard",
        "System",
        "Microsoft.CSharp",
        "Microsoft.VisualBasic",
        "Microsoft.Win32.Primitives",
        "Mono.Security",
        "Mono.Posix",
        "Mono.CSharp",
    };

    private static readonly string[] MonoBclPrefixes =
    [
        "System.",
        "Mono.",
    ];

    private static readonly HashSet<string> BepInExCoreWhitelist = new(StringComparer.OrdinalIgnoreCase)
    {
        "0Harmony",
        "BepInEx.Core",
        "BepInEx.Preloader.Core",
        "BepInEx.Unity.Common",
        "BepInEx.Unity.Mono",
        "BepInEx.Unity.IL2CPP",
        "Il2CppInterop.Common",
        "Il2CppInterop.Runtime",
        "Il2CppInterop.HarmonySupport",
        "MonoMod.RuntimeDetour",
        "MonoMod.Utils",
        "SemanticVersioning",
    };

    private static readonly HashSet<string> Il2CppNoiseAttributes = new(StringComparer.Ordinal)
    {
        "CallerCountAttribute",
        "CachedScanResultsAttribute",
        "ObfuscatedNameAttribute",
    };

    private readonly ILogger<ModRefsService> _logger = logger;
    private readonly RepoConfigService _configService = configService;

    [GeneratedRegex(@"[^A-Za-z0-9_.-]+")]
    private static partial Regex NonIdentifierCharsRegex();

    [GeneratedRegex(@"[^A-Za-z0-9-]+")]
    private static partial Regex NonPrereleaseCharsRegex();

    public PackRefsResult PackRefs(PackRefsOptions options)
    {
        var resolved = _configService.Load(options.RepoPath);
        var repoRoot = resolved.RepoRoot;
        var game = resolved.Bind<ModGameConfig>("game");
        resolved.TryBind<ModDatasetsConfig>("datasets", out var datasets);

        var backend = ResolveBackend(repoRoot, game.ScriptingBackend);
        var tfm = GetTargetFramework(backend);
        var doPublicize = backend == "mono" && options.Publicize;
        var packageId = BuildPackageId(game.Name, repoRoot);

        var outputDir = string.IsNullOrWhiteSpace(options.OutputDir)
            ? Path.Combine(repoRoot, DefaultModRelativeDir, DefaultRefsSubdir)
            : Path.GetFullPath(options.OutputDir);

        var gameDllsDir = ResolveGameDllsDir(resolved, game, datasets, backend);
        if (!Directory.Exists(gameDllsDir))
            throw new DirectoryNotFoundException($"Game assembly directory not found: '{gameDllsDir}'.");

        var bepInExCoreDir = Path.Combine(repoRoot, "extracted", "bepinex-libs", "output", "core");
        var plansRoot = ResolvePolishPlansDir(resolved, datasets);

        var inputs = new List<(string Path, bool IsGame)>();
        foreach (var dll in Directory.GetFiles(gameDllsDir, "*.dll").OrderBy(p => p, StringComparer.OrdinalIgnoreCase))
        {
            var stem = Path.GetFileNameWithoutExtension(dll);
            if (backend == "mono" && IsMonoBcl(stem))
                continue;

            inputs.Add((dll, true));
        }

        if (options.IncludeBepInEx)
        {
            if (!Directory.Exists(bepInExCoreDir))
            {
                throw new DirectoryNotFoundException(
                    $"BepInEx core directory not found: '{bepInExCoreDir}'. Run './extracted/bepinex-libs/extract.sh' first or pass --no-bepinex.");
            }

            foreach (var dll in Directory.GetFiles(bepInExCoreDir, "*.dll").OrderBy(p => p, StringComparer.OrdinalIgnoreCase))
            {
                var stem = Path.GetFileNameWithoutExtension(dll);
                if (!BepInExCoreWhitelist.Contains(stem))
                    continue;

                inputs.Add((dll, false));
            }
        }

        var payloadEntries = new List<(string EntryName, byte[] Data)>();
        var seenFileNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var publicizedAssemblies = new List<string>();
        var gameAssemblyCount = 0;
        var bepInExAssemblyCount = 0;
        long rawBytesTotal = 0;
        long strippedBytesTotal = 0;
        var pubTypesTotal = 0;
        var pubFieldsTotal = 0;
        var pubMethodsTotal = 0;
        var strippedFieldsTotal = 0;
        var strippedAttrsTotal = 0;
        var xmlDocFiles = 0;
        var polishPlanFiles = 0;
        var polishCommentsMatched = 0;
        var polishCommentsTotal = 0;

        foreach (var (dllPath, isGame) in inputs)
        {
            var fileName = Path.GetFileName(dllPath);
            var stem = Path.GetFileNameWithoutExtension(dllPath);
            if (!seenFileNames.Add(fileName))
                continue;

            var rawLen = new FileInfo(dllPath).Length;
            var module = ModuleDefinition.FromFile(dllPath);

            // Drop MonoMod's own IgnoresAccessChecksToAttribute from stripped ref assemblies so mods
            // embed a self-contained internal attribute and never depend on MonoMod.Utils at test/reflection time.
            if (doPublicize && !isGame)
            {
                for (var i = module.TopLevelTypes.Count - 1; i >= 0; i--)
                {
                    var t = module.TopLevelTypes[i];
                    if (t.Namespace?.Value == "System.Runtime.CompilerServices"
                        && t.Name?.Value == "IgnoresAccessChecksToAttribute")
                    {
                        module.TopLevelTypes.RemoveAt(i);
                    }
                }
            }

            if (options.IncludeXmlDocs)
            {
                if (isGame)
                {
                    var assemblyPlansDir = Path.Combine(plansRoot, stem);
                    if (Directory.Exists(assemblyPlansDir))
                    {
                        var (xmlContent, xmlStats) = ModXmlDocHarvester.HarvestFromPlans(
                            assemblyPlansDir,
                            module,
                            isIl2Cpp: backend == "il2cpp");
                        polishPlanFiles += xmlStats.PlanFiles;
                        polishCommentsTotal += xmlStats.TotalComments;
                        polishCommentsMatched += xmlStats.MatchedComments;
                        if (xmlContent is not null)
                        {
                            payloadEntries.Add(($"ref/{tfm}/{stem}.xml", Encoding.UTF8.GetBytes(xmlContent)));
                            xmlDocFiles++;
                        }
                    }
                }
                else if (!isGame)
                {
                    var coreXmlPath = Path.ChangeExtension(dllPath, ".xml");
                    if (File.Exists(coreXmlPath))
                    {
                        payloadEntries.Add(($"ref/{tfm}/{stem}.xml", File.ReadAllBytes(coreXmlPath)));
                        xmlDocFiles++;
                    }
                }
            }

            if (doPublicize && isGame)
            {
                var pub = ModAssemblyPublicizer.PublicizeModule(module);
                pubTypesTotal += pub.Types;
                pubFieldsTotal += pub.Fields;
                pubMethodsTotal += pub.Methods;
                if (module.Assembly?.Name?.Value is { } asmName)
                    publicizedAssemblies.Add(asmName);
            }

            var (strippedBytes, fieldsRemoved, attrsRemoved) = StripModule(
                module,
                dllPath,
                stripIl2Cpp: backend == "il2cpp" && isGame);

            rawBytesTotal += rawLen;
            strippedBytesTotal += strippedBytes.Length;
            strippedFieldsTotal += fieldsRemoved;
            strippedAttrsTotal += attrsRemoved;

            if (isGame)
                gameAssemblyCount++;
            else
                bepInExAssemblyCount++;

            payloadEntries.Add(($"ref/{tfm}/{fileName}", strippedBytes));
        }

        if (doPublicize && publicizedAssemblies.Count > 0)
        {
            payloadEntries.Add((
                $"build/{packageId}.props",
                Encoding.UTF8.GetBytes(BuildIgnoresAccessChecksProps(publicizedAssemblies))));
            payloadEntries.Add((
                $"build/{packageId}.targets",
                Encoding.UTF8.GetBytes(BuildIgnoresAccessChecksAttrTargets())));
            payloadEntries.Add((
                "build/Sfm.IgnoresAccessChecksToAttribute.g.cs",
                Encoding.UTF8.GetBytes(BuildIgnoresAccessChecksAttrSource())));
        }

        payloadEntries.Sort((a, b) => StringComparer.Ordinal.Compare(a.EntryName, b.EntryName));
        var contentHash = ComputePayloadHash(payloadEntries);
        var packageVersion = BuildPackageVersion(game.Version, contentHash);

        Directory.CreateDirectory(outputDir);
        var nupkgPath = Path.Combine(outputDir, $"{packageId}.{packageVersion}.nupkg");
        var tempPath = Path.Combine(outputDir, $".{packageId}.{Guid.NewGuid():N}.nupkg.tmp");

        try
        {
            using (var fs = File.Create(tempPath))
            using (var zip = new ZipArchive(fs, ZipArchiveMode.Create, leaveOpen: false))
            {
                WriteTextEntry(zip, "[Content_Types].xml", BuildContentTypesXml());
                WriteTextEntry(zip, "_rels/.rels", BuildRelsXml(packageId));
                WriteTextEntry(zip, $"{packageId}.nuspec", BuildNuspecXml(packageId, packageVersion, game, backend, tfm, doPublicize));

                foreach (var (entryName, data) in payloadEntries)
                    WriteBytesEntry(zip, entryName, data);
            }

            File.Move(tempPath, nupkgPath, overwrite: true);
        }
        catch
        {
            if (File.Exists(tempPath))
                File.Delete(tempPath);
            throw;
        }

        var removedPackages = new List<string>();
        if (options.Clean)
        {
            var expectedFileName = Path.GetFileName(nupkgPath);
            foreach (var existing in Directory.GetFiles(outputDir, $"{packageId}.*.nupkg").OrderBy(p => p, StringComparer.OrdinalIgnoreCase))
            {
                if (string.Equals(Path.GetFileName(existing), expectedFileName, StringComparison.OrdinalIgnoreCase))
                    continue;

                File.Delete(existing);
                removedPackages.Add(Path.GetFileName(existing));
            }
        }

        var packageBytes = new FileInfo(nupkgPath).Length;
        _logger.LogInformation(
            "Packed {PackageId} {PackageVersion} ({Backend}/{Tfm}): {GameCount} game + {BepCount} BepInEx assemblies, {XmlCount} XML docs -> {Bytes} bytes",
            packageId,
            packageVersion,
            backend,
            tfm,
            gameAssemblyCount,
            bepInExAssemblyCount,
            xmlDocFiles,
            packageBytes);

        return new PackRefsResult
        {
            Command = "pack-refs",
            Backend = backend,
            TargetFramework = tfm,
            PackageId = packageId,
            PackageVersion = packageVersion,
            PackagePath = nupkgPath,
            ContentHash = contentHash,
            PackageBytes = packageBytes,
            GameAssemblyCount = gameAssemblyCount,
            BepInExAssemblyCount = bepInExAssemblyCount,
            RawAssemblyBytes = rawBytesTotal,
            StrippedAssemblyBytes = strippedBytesTotal,
            Publicized = doPublicize,
            PublicizedTypes = pubTypesTotal,
            PublicizedFields = pubFieldsTotal,
            PublicizedMethods = pubMethodsTotal,
            StrippedIl2CppFields = strippedFieldsTotal,
            StrippedIl2CppAttributes = strippedAttrsTotal,
            XmlDocFiles = xmlDocFiles,
            PolishPlanFiles = polishPlanFiles,
            PolishCommentsMatched = polishCommentsMatched,
            PolishCommentsTotal = polishCommentsTotal,
            RemovedPackages = removedPackages,
        };
    }

    public SyncModsResult Sync(SyncModsOptions options)
    {
        var resolved = _configService.Load(options.RepoPath);
        var repoRoot = resolved.RepoRoot;
        var game = resolved.Bind<ModGameConfig>("game");

        var backend = ResolveBackend(repoRoot, game.ScriptingBackend);
        var tfm = GetTargetFramework(backend);
        var packageId = BuildPackageId(game.Name, repoRoot);

        var modDir = string.IsNullOrWhiteSpace(options.ModDir)
            ? Path.Combine(repoRoot, DefaultModRelativeDir)
            : Path.GetFullPath(options.ModDir);

        var srcDir = Path.Combine(modDir, "src");
        if (!Directory.Exists(srcDir))
            throw new DirectoryNotFoundException($"Mod source directory not found: '{srcDir}'.");

        var defaultRefsDir = Path.Combine(modDir, DefaultRefsSubdir);
        var refsDir = string.IsNullOrWhiteSpace(options.RefsDir)
            ? defaultRefsDir
            : Path.GetFullPath(options.RefsDir);

        PackRefsResult? packResult = null;
        string packageVersion;

        if (options.Pack)
        {
            packResult = PackRefs(new PackRefsOptions(
                RepoPath: repoRoot,
                OutputDir: refsDir,
                Clean: true,
                Publicize: options.Publicize,
                IncludeXmlDocs: options.IncludeXmlDocs,
                IncludeBepInEx: options.IncludeBepInEx));
            packageVersion = packResult.PackageVersion;
        }
        else if (!string.IsNullOrWhiteSpace(options.PackageVersion))
        {
            packageVersion = options.PackageVersion.Trim();
        }
        else
        {
            packageVersion = DiscoverSinglePackageVersion(refsDir, packageId);
        }

        var gamePropsPath = Path.Combine(modDir, GamePropsRelativePath);
        var gamePropsDir = Path.GetDirectoryName(gamePropsPath)!;
        Directory.CreateDirectory(gamePropsDir);

        string? customRefsRelativeDir = null;
        if (!string.Equals(
                PathSafety.NormalizeDirectoryPath(refsDir),
                PathSafety.NormalizeDirectoryPath(defaultRefsDir),
                StringComparison.Ordinal))
        {
            customRefsRelativeDir = Path.GetRelativePath(gamePropsDir, refsDir).Replace('\\', '/');
        }

        var propsContent = BuildGamePropsXml(backend, packageId, packageVersion, customRefsRelativeDir);
        var tempPropsPath = Path.Combine(gamePropsDir, $".Game.{Guid.NewGuid():N}.props.tmp");
        try
        {
            File.WriteAllText(tempPropsPath, propsContent, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
            File.Move(tempPropsPath, gamePropsPath, overwrite: true);
        }
        catch
        {
            if (File.Exists(tempPropsPath))
                File.Delete(tempPropsPath);
            throw;
        }

        _logger.LogInformation(
            "Synced {GamePropsPath} for {PackageId} {PackageVersion} ({Backend}/{Tfm})",
            gamePropsPath,
            packageId,
            packageVersion,
            backend,
            tfm);

        return new SyncModsResult
        {
            Command = "sync",
            Backend = backend,
            TargetFramework = tfm,
            PackageId = packageId,
            PackageVersion = packageVersion,
            GamePropsPath = gamePropsPath,
            RefsDir = refsDir,
            Pack = packResult,
        };
    }

    internal static string BuildPackageId(string? gameName, string repoRoot)
    {
        var raw = string.IsNullOrWhiteSpace(gameName) ? Path.GetFileName(repoRoot) : gameName;
        var cleaned = NonIdentifierCharsRegex().Replace(raw, "");
        return $"Sfm.GameRefs.{(string.IsNullOrWhiteSpace(cleaned) ? "Game" : cleaned)}";
    }

    internal static string BuildPackageVersion(string? rawGameVersion, string contentHash8)
    {
        var trimmed = (rawGameVersion ?? "").Trim();
        var main = trimmed;
        string? pre = null;
        var dash = trimmed.IndexOf('-');
        if (dash >= 0)
        {
            main = trimmed[..dash];
            pre = trimmed[(dash + 1)..];
        }

        var parts = main.Split('.', StringSplitOptions.RemoveEmptyEntries);
        string coreVersion;
        var preSegments = new List<string>();

        if (parts.Length == 1 && parts[0].All(char.IsDigit) && int.TryParse(parts[0], out var singleNum))
        {
            coreVersion = $"0.0.{singleNum}";
        }
        else if (parts.Length == 2
                 && int.TryParse(parts[0], out var maj2)
                 && int.TryParse(parts[1], out var min2))
        {
            coreVersion = $"{maj2}.{min2}.0";
        }
        else if (parts.Length >= 3
                 && int.TryParse(parts[0], out var maj3)
                 && int.TryParse(parts[1], out var min3)
                 && int.TryParse(parts[2], out var pat3))
        {
            coreVersion = $"{maj3}.{min3}.{pat3}";
        }
        else
        {
            coreVersion = "0.0.0";
            if (!string.IsNullOrWhiteSpace(main))
                preSegments.Add(SanitizePrereleaseSegment("v" + main));
        }

        if (!string.IsNullOrWhiteSpace(pre))
        {
            foreach (var seg in pre.Split('.', StringSplitOptions.RemoveEmptyEntries))
            {
                var cleaned = SanitizePrereleaseSegment(seg);
                if (!string.IsNullOrEmpty(cleaned))
                    preSegments.Add(cleaned);
            }
        }

        preSegments.Add("sfm");
        preSegments.Add(contentHash8);
        return $"{coreVersion}-{string.Join('.', preSegments)}";
    }

    private static string SanitizePrereleaseSegment(string segment)
    {
        var cleaned = NonPrereleaseCharsRegex().Replace(segment, "");
        if (cleaned.Length == 0)
            return "";

        // SemVer 2.0 forbids leading zeros on all-numeric prerelease identifiers (except "0").
        if (cleaned.All(char.IsDigit) && cleaned.Length > 1 && cleaned[0] == '0')
            cleaned = cleaned.TrimStart('0');

        return cleaned.Length == 0 ? "0" : cleaned;
    }

    private static string DiscoverSinglePackageVersion(string refsDir, string packageId)
    {
        if (!Directory.Exists(refsDir))
        {
            throw new DirectoryNotFoundException(
                $"Refs directory not found: '{refsDir}'. Run 'sfm-tools mods sync' without --no-pack or pass --package-version.");
        }

        var prefix = packageId + ".";
        var matches = Directory.GetFiles(refsDir, $"{packageId}.*.nupkg")
            .OrderBy(p => p, StringComparer.OrdinalIgnoreCase)
            .ToList();

        if (matches.Count == 0)
        {
            throw new FileNotFoundException(
                $"No '{packageId}.*.nupkg' found in '{refsDir}'. Run 'sfm-tools mods sync' without --no-pack or pass --package-version.");
        }

        if (matches.Count > 1)
        {
            throw new InvalidOperationException(
                $"Multiple '{packageId}.*.nupkg' files found in '{refsDir}': {string.Join(", ", matches.Select(Path.GetFileName))}. Remove stale packages or pass --package-version.");
        }

        var fileName = Path.GetFileName(matches[0]);
        var version = fileName[prefix.Length..^".nupkg".Length];
        if (string.IsNullOrWhiteSpace(version))
            throw new InvalidOperationException($"Could not extract package version from '{fileName}'.");

        return version;
    }

    private static string ResolveBackend(string repoRoot, string? configuredBackend)
    {
        if (!string.IsNullOrWhiteSpace(configuredBackend))
        {
            var normalized = configuredBackend.Trim().ToLowerInvariant();
            if (normalized is "mono" or "il2cpp")
                return normalized;

            throw new InvalidOperationException(
                $"Unsupported game.scriptingBackend '{configuredBackend}' (expected 'il2cpp' or 'mono').");
        }

        return Directory.Exists(Path.Combine(repoRoot, "extracted", "bepinex-libs", "output", "interop"))
            ? "il2cpp"
            : "mono";
    }

    private static string GetTargetFramework(string backend) =>
        backend == "mono" ? "netstandard2.1" : "net6.0";

    private static string ResolveGameDllsDir(
        ResolvedConfig resolved,
        ModGameConfig game,
        ModDatasetsConfig? datasets,
        string backend)
    {
        if (backend == "mono")
        {
            if (!string.IsNullOrWhiteSpace(datasets?.ManagedDir))
                return resolved.ResolvePath(datasets.ManagedDir);

            if (string.IsNullOrWhiteSpace(game.DataDir))
                throw new InvalidOperationException("game.dataDir or datasets.managedDir must be configured for Mono games.");

            return Path.Combine(resolved.RepoRoot, "original", "files", game.DataDir, "Managed");
        }

        return Path.Combine(resolved.RepoRoot, "extracted", "bepinex-libs", "output", "interop");
    }

    private static string ResolvePolishPlansDir(ResolvedConfig resolved, ModDatasetsConfig? datasets)
    {
        if (!string.IsNullOrWhiteSpace(datasets?.PolishedRoot))
        {
            var polishedOutput = resolved.ResolvePath(datasets.PolishedRoot);
            var parent = Path.GetDirectoryName(PathSafety.NormalizeDirectoryPath(polishedOutput));
            if (!string.IsNullOrEmpty(parent))
                return Path.Combine(parent, "plans");
        }

        return Path.Combine(resolved.RepoRoot, "extracted", "polished-cs", "plans");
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

    private static (byte[] Bytes, int FieldsRemoved, int AttrsRemoved) StripModule(
        ModuleDefinition module,
        string dllPath,
        bool stripIl2Cpp)
    {
        module.Resources.Clear();
        module.DebugData.Clear();

        var fieldsRemoved = 0;
        var attrsRemoved = 0;

        if (stripIl2Cpp)
        {
            attrsRemoved += RemoveNoiseAttributes(module.CustomAttributes);
            if (module.Assembly is not null)
                attrsRemoved += RemoveNoiseAttributes(module.Assembly.CustomAttributes);
        }

        foreach (var type in module.GetAllTypes())
        {
            if (stripIl2Cpp)
                attrsRemoved += RemoveNoiseAttributes(type.CustomAttributes);

            for (var i = type.Methods.Count - 1; i >= 0; i--)
            {
                var method = type.Methods[i];
                method.CilMethodBody = null;
                method.NativeMethodBody = null;

                if (stripIl2Cpp)
                {
                    attrsRemoved += RemoveNoiseAttributes(method.CustomAttributes);
                    foreach (var paramDef in method.ParameterDefinitions)
                        attrsRemoved += RemoveNoiseAttributes(paramDef.CustomAttributes);
                }
            }

            for (var i = type.Fields.Count - 1; i >= 0; i--)
            {
                var field = type.Fields[i];
                if (stripIl2Cpp
                    && field.IsPrivate
                    && field.IsStatic
                    && field.Name is { } fname
                    && (fname.Value.StartsWith("NativeMethodInfoPtr_", StringComparison.Ordinal)
                        || fname.Value.StartsWith("NativeFieldInfoPtr_", StringComparison.Ordinal)))
                {
                    type.Fields.RemoveAt(i);
                    fieldsRemoved++;
                    continue;
                }

                if (stripIl2Cpp)
                    attrsRemoved += RemoveNoiseAttributes(field.CustomAttributes);
            }

            if (stripIl2Cpp)
            {
                foreach (var prop in type.Properties)
                    attrsRemoved += RemoveNoiseAttributes(prop.CustomAttributes);
                foreach (var ev in type.Events)
                    attrsRemoved += RemoveNoiseAttributes(ev.CustomAttributes);
            }
        }

        EnsureReferenceAssemblyAttribute(module);

        var bag = new DiagnosticBag();
        var imageBuilder = new ManagedPEImageBuilder(bag);
        var peImage = imageBuilder.CreateImage(module);
        if (peImage.HasFailed)
        {
            var errors = string.Join("; ", bag.Exceptions.Select(e => e.Message));
            throw new InvalidOperationException($"Failed to build stripped PE for '{dllPath}': {errors}");
        }

        using var ms = new MemoryStream();
        var fileBuilder = new ManagedPEFileBuilder();
        fileBuilder.CreateFile(peImage.ConstructedImage!).Write(ms);
        return (ms.ToArray(), fieldsRemoved, attrsRemoved);
    }

    private static int RemoveNoiseAttributes(IList<CustomAttribute> attributes)
    {
        var removed = 0;
        for (var i = attributes.Count - 1; i >= 0; i--)
        {
            var attrTypeName = attributes[i].Constructor?.DeclaringType?.Name?.Value;
            if (attrTypeName is not null && Il2CppNoiseAttributes.Contains(attrTypeName))
            {
                attributes.RemoveAt(i);
                removed++;
            }
        }

        return removed;
    }

    private static void EnsureReferenceAssemblyAttribute(ModuleDefinition module)
    {
        if (module.Assembly is null)
            return;

        var alreadyHas = module.Assembly.CustomAttributes.Any(a =>
            a.Constructor?.DeclaringType?.FullName == "System.Runtime.CompilerServices.ReferenceAssemblyAttribute");
        if (alreadyHas)
            return;

        var corLibScope = module.CorLibTypeFactory.CorLibScope;

        var attrTypeRef = new TypeReference(
            module,
            corLibScope,
            "System.Runtime.CompilerServices",
            "ReferenceAssemblyAttribute");

        var ctorSig = MethodSignature.CreateInstance(module.CorLibTypeFactory.Void);
        var ctorRef = new MemberReference(attrTypeRef, ".ctor", ctorSig);
        module.Assembly.CustomAttributes.Add(new CustomAttribute(ctorRef, new CustomAttributeSignature()));
    }

    private static string ComputePayloadHash(List<(string EntryName, byte[] Data)> entries)
    {
        using var hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var sep = new byte[] { 0, };
        foreach (var (entryName, data) in entries)
        {
            hasher.AppendData(Encoding.UTF8.GetBytes(entryName));
            hasher.AppendData(sep);
            hasher.AppendData(BitConverter.GetBytes(data.Length));
            hasher.AppendData(sep);
            hasher.AppendData(data);
        }

        var fullHex = Convert.ToHexStringLower(hasher.GetHashAndReset());
        return fullHex[..8];
    }

    private static string BuildGamePropsXml(
        string backend,
        string packageId,
        string packageVersion,
        string? customRefsRelativeDir)
    {
        var sb = new StringBuilder();
        sb.AppendLine("<!-- Generated by sfm-tools mods sync; do not edit by hand. -->");
        sb.AppendLine("<Project>");
        sb.AppendLine("  <PropertyGroup>");
        sb.Append("    <ScriptingBackend>").Append(SecurityElement.Escape(backend)).AppendLine("</ScriptingBackend>");
        sb.Append("    <GameRefsPackageId>").Append(SecurityElement.Escape(packageId)).AppendLine("</GameRefsPackageId>");
        sb.Append("    <GameRefsPackageVersion>").Append(SecurityElement.Escape(packageVersion)).AppendLine("</GameRefsPackageVersion>");
        if (!string.IsNullOrWhiteSpace(customRefsRelativeDir))
        {
            sb.Append("    <GameRefsSourceDir>$([System.IO.Path]::GetFullPath('$(MSBuildThisFileDirectory)")
                .Append(SecurityElement.Escape(customRefsRelativeDir))
                .AppendLine("'))</GameRefsSourceDir>");
        }

        sb.AppendLine("  </PropertyGroup>");
        sb.AppendLine("</Project>");
        return sb.ToString();
    }

    private static string BuildIgnoresAccessChecksProps(IEnumerable<string> assemblyNames)
    {
        var sb = new StringBuilder();
        sb.AppendLine("<Project>");
        sb.AppendLine("  <ItemGroup>");
        foreach (var asm in assemblyNames.Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(x => x, StringComparer.OrdinalIgnoreCase))
        {
            sb.AppendLine("    <AssemblyAttribute Include=\"System.Runtime.CompilerServices.IgnoresAccessChecksToAttribute\">");
            sb.Append("      <_Parameter1>").Append(SecurityElement.Escape(asm)).AppendLine("</_Parameter1>");
            sb.AppendLine("    </AssemblyAttribute>");
        }

        sb.AppendLine("  </ItemGroup>");
        sb.AppendLine("</Project>");
        return sb.ToString();
    }

    private static string BuildIgnoresAccessChecksAttrTargets() =>
        """
        <Project>
          <Target Name="CopySfmIgnoresAccessChecksToAttribute"
                  BeforeTargets="CoreCompile"
                  Condition="'$(DesignTimeBuild)' != 'true'">
            <PropertyGroup>
              <_SfmIgnoresAttrFile>$(IntermediateOutputPath)Sfm.IgnoresAccessChecksToAttribute.g.cs</_SfmIgnoresAttrFile>
            </PropertyGroup>
            <Copy SourceFiles="$(MSBuildThisFileDirectory)Sfm.IgnoresAccessChecksToAttribute.g.cs"
                  DestinationFiles="$(_SfmIgnoresAttrFile)"
                  SkipUnchangedFiles="true" />
            <ItemGroup>
              <Compile Include="$(_SfmIgnoresAttrFile)" />
              <FileWrites Include="$(_SfmIgnoresAttrFile)" />
            </ItemGroup>
          </Target>
        </Project>
        """;

    private static string BuildIgnoresAccessChecksAttrSource() =>
        """
        // <auto-generated/>
        #nullable enable

        namespace System.Runtime.CompilerServices
        {
            [global::System.AttributeUsage(global::System.AttributeTargets.Assembly, AllowMultiple = true)]
            internal sealed class IgnoresAccessChecksToAttribute : global::System.Attribute
            {
                public IgnoresAccessChecksToAttribute(string assemblyName) => AssemblyName = assemblyName;
                public string AssemblyName { get; }
            }
        }
        """;

    private static void WriteTextEntry(ZipArchive zip, string entryName, string content) =>
        WriteBytesEntry(zip, entryName, Encoding.UTF8.GetBytes(content));

    private static void WriteBytesEntry(ZipArchive zip, string entryName, byte[] data)
    {
        var entry = zip.CreateEntry(entryName, CompressionLevel.Optimal);
        entry.LastWriteTime = DeterministicTimestamp;
        using var stream = entry.Open();
        stream.Write(data, 0, data.Length);
    }

    private static string BuildContentTypesXml() =>
        """
        <?xml version="1.0" encoding="utf-8"?>
        <Types xmlns="http://schemas.openxmlformats.org/package/2006/content-types">
          <Default Extension="rels" ContentType="application/vnd.openxmlformats-package.relationships+xml" />
          <Default Extension="nuspec" ContentType="application/octet" />
          <Default Extension="dll" ContentType="application/octet" />
          <Default Extension="xml" ContentType="application/octet" />
          <Default Extension="props" ContentType="application/octet" />
          <Default Extension="targets" ContentType="application/octet" />
          <Default Extension="cs" ContentType="application/octet" />
        </Types>
        """;

    private static string BuildRelsXml(string packageId) =>
        $"""
         <?xml version="1.0" encoding="utf-8"?>
         <Relationships xmlns="http://schemas.openxmlformats.org/package/2006/relationships">
           <Relationship Type="http://schemas.microsoft.com/packaging/2010/07/manifest" Target="/{SecurityElement.Escape(packageId)}.nuspec" Id="R1" />
         </Relationships>
         """;

    private static string BuildNuspecXml(
        string id,
        string version,
        ModGameConfig game,
        string backend,
        string tfm,
        bool publicized) =>
        $"""
         <?xml version="1.0" encoding="utf-8"?>
         <package xmlns="http://schemas.microsoft.com/packaging/2013/05/nuspec.xsd">
           <metadata>
             <id>{SecurityElement.Escape(id)}</id>
             <version>{SecurityElement.Escape(version)}</version>
             <authors>SFM</authors>
             <description>Stripped compile-time reference assemblies for {SecurityElement.Escape(game.Name)} ({SecurityElement.Escape(backend)} / {tfm}{(publicized ? ", publicized" : "")}).</description>
             <dependencies>
               <group targetFramework="{tfm}" />
             </dependencies>
           </metadata>
         </package>
         """;
}
