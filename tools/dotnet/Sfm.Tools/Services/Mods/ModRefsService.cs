using System.Xml.Linq;
using AsmResolver.DotNet;
using Microsoft.Extensions.Logging;
using Sfm.Common.Services;
using Sfm.Common.Services.Config;
using Sfm.Common.Services.Serialization;

namespace Sfm.Tools.Services.Mods;

public sealed class ModRefsService(
    ILogger<ModRefsService> logger,
    RepoConfigService configService,
    SerializationService serialization)
{
    private const string GamePropsRelativePath = "src/Build/Game.props";

    private readonly ILogger<ModRefsService> _logger = logger;
    private readonly RepoConfigService _configService = configService;
    private readonly SerializationService _serialization = serialization;

    public PackRefsResult PackRefs(PackRefsOptions options)
    {
        var context = ModRefsConfigResolver.ResolveContext(_configService, options.RepoRoot);
        var outputDir = string.IsNullOrWhiteSpace(options.OutputDir)
            ? Path.Combine(context.RepoRoot, ModRefsConfigResolver.DefaultModRelativeDir, ModRefsConfigResolver.DefaultRefsSubdir)
            : Path.GetFullPath(options.OutputDir);

        return PackRefsCore(context, outputDir, options.Clean, options.Publicize, options.IncludeXmlDocs);
    }

    public SyncModsResult Sync(SyncModsOptions options)
    {
        var context = ModRefsConfigResolver.ResolveContext(_configService, options.RepoRoot);
        var modDir = string.IsNullOrWhiteSpace(options.ModDir)
            ? Path.Combine(context.RepoRoot, ModRefsConfigResolver.DefaultModRelativeDir)
            : Path.GetFullPath(options.ModDir);

        var srcDir = Path.Combine(modDir, "src");
        if (!Directory.Exists(srcDir))
            throw new DirectoryNotFoundException($"Mod source directory not found: '{srcDir}'.");

        var refsDir = Path.Combine(modDir, ModRefsConfigResolver.DefaultRefsSubdir);
        var packResult = PackRefsCore(context, refsDir, clean: true, options.Publicize, options.IncludeXmlDocs);

        var gamePropsPath = Path.Combine(modDir, GamePropsRelativePath);
        WriteGameProps(gamePropsPath, context.Backend, context.PackageId, packResult.PackageVersion);

        _logger.LogInformation(
            "Synced {GamePropsPath} for {PackageId} {PackageVersion} ({Backend}/{Tfm})",
            gamePropsPath,
            context.PackageId,
            packResult.PackageVersion,
            context.Backend,
            context.TargetFramework);

        return new SyncModsResult
        {
            Command = "sync",
            Backend = context.Backend,
            TargetFramework = context.TargetFramework,
            PackageId = context.PackageId,
            PackageVersion = packResult.PackageVersion,
            GamePropsPath = gamePropsPath,
            RefsDir = refsDir,
            Pack = packResult,
        };
    }

    private PackRefsResult PackRefsCore(
        ModRefsContext context,
        string outputDir,
        bool clean,
        bool publicize,
        bool includeXmlDocs)
    {
        var doPublicize = context.Backend == "mono" && publicize;
        var inputs = ModRefsConfigResolver.CollectInputAssemblies(context, _logger);

        var payloadEntries = new List<(string EntryName, byte[] Data)>();
        var publicizedAssemblies = new List<string>();
        var acc = new PackAccumulator();

        foreach (var input in inputs)
            ProcessAssembly(input, context, doPublicize, includeXmlDocs, payloadEntries, publicizedAssemblies, ref acc);

        if (doPublicize && publicizedAssemblies.Count > 0)
            ModRefsNupkgBuilder.AddPublicizedBuildAssets(payloadEntries, context.PackageId, publicizedAssemblies);

        payloadEntries.Sort((a, b) => StringComparer.Ordinal.Compare(a.EntryName, b.EntryName));
        var contentHash = ModRefsNupkgBuilder.ComputePayloadHash(payloadEntries);
        var packageVersion = ModRefsNupkgBuilder.BuildPackageVersion(context.Game.Version, contentHash);

        var nupkgPath = Path.Combine(outputDir, $"{context.PackageId}.{packageVersion}.nupkg");
        ModRefsNupkgBuilder.WritePackage(nupkgPath, context.PackageId, packageVersion, context, doPublicize, payloadEntries);

        var removedPackages = clean
            ? ModRefsNupkgBuilder.CleanStalePackages(outputDir, context.PackageId, Path.GetFileName(nupkgPath))
            : [];

        var packageBytes = new FileInfo(nupkgPath).Length;
        _logger.LogInformation(
            "Packed {PackageId} {PackageVersion} ({Backend}/{Tfm}): {GameCount} game + {BepCount} BepInEx assemblies, {XmlCount} XML docs -> {Bytes} bytes",
            context.PackageId,
            packageVersion,
            context.Backend,
            context.TargetFramework,
            acc.GameAssemblyCount,
            acc.BepInExAssemblyCount,
            acc.XmlDocFiles,
            packageBytes);

        return new PackRefsResult
        {
            Command = "pack-refs",
            Backend = context.Backend,
            TargetFramework = context.TargetFramework,
            PackageId = context.PackageId,
            PackageVersion = packageVersion,
            PackagePath = nupkgPath,
            ContentHash = contentHash,
            PackageBytes = packageBytes,
            GameAssemblyCount = acc.GameAssemblyCount,
            BepInExAssemblyCount = acc.BepInExAssemblyCount,
            RawAssemblyBytes = acc.RawAssemblyBytes,
            StrippedAssemblyBytes = acc.StrippedAssemblyBytes,
            Publicized = doPublicize,
            PublicizedTypes = acc.PublicizedTypes,
            PublicizedFields = acc.PublicizedFields,
            PublicizedMethods = acc.PublicizedMethods,
            StrippedIl2CppFields = acc.StrippedIl2CppFields,
            StrippedIl2CppAttributes = acc.StrippedIl2CppAttributes,
            XmlDocFiles = acc.XmlDocFiles,
            PolishPlanFiles = acc.PolishPlanFiles,
            PolishCommentsMatched = acc.PolishCommentsMatched,
            PolishCommentsTotal = acc.PolishCommentsTotal,
            RemovedPackages = removedPackages,
        };
    }

    private void ProcessAssembly(
        InputAssembly input,
        ModRefsContext context,
        bool doPublicize,
        bool includeXmlDocs,
        List<(string EntryName, byte[] Data)> payloadEntries,
        List<string> publicizedAssemblies,
        ref PackAccumulator acc)
    {
        var fileName = Path.GetFileName(input.Path);
        var stem = Path.GetFileNameWithoutExtension(input.Path);
        var rawLen = new FileInfo(input.Path).Length;
        var module = ModuleDefinition.FromFile(input.Path);

        if (doPublicize)
            ModAssemblyStripper.RemoveIgnoresAccessChecksToAttribute(module);

        if (includeXmlDocs)
        {
            if (input.IsGame)
            {
                var assemblyPlansDir = Path.Combine(context.PolishPlansDir, stem);
                if (Directory.Exists(assemblyPlansDir))
                {
                    var (xmlBytes, xmlStats) = ModXmlDocHarvester.HarvestFromPlans(
                        assemblyPlansDir,
                        module,
                        isIl2Cpp: context.Backend == "il2cpp",
                        _serialization,
                        _logger);
                    acc.PolishPlanFiles += xmlStats.PlanFiles;
                    acc.PolishCommentsTotal += xmlStats.TotalComments;
                    acc.PolishCommentsMatched += xmlStats.MatchedComments;
                    if (xmlBytes is not null)
                    {
                        payloadEntries.Add(($"ref/{context.TargetFramework}/{stem}.xml", xmlBytes));
                        acc.XmlDocFiles++;
                    }
                }
            }
            else
            {
                var coreXmlPath = Path.ChangeExtension(input.Path, ".xml");
                if (File.Exists(coreXmlPath))
                {
                    payloadEntries.Add(($"ref/{context.TargetFramework}/{stem}.xml", File.ReadAllBytes(coreXmlPath)));
                    acc.XmlDocFiles++;
                }
            }
        }

        if (doPublicize && input.IsGame)
        {
            var pub = ModAssemblyPublicizer.PublicizeModule(module);
            acc.PublicizedTypes += pub.Types;
            acc.PublicizedFields += pub.Fields;
            acc.PublicizedMethods += pub.Methods;
            if (module.Assembly?.Name?.Value is { } asmName)
                publicizedAssemblies.Add(asmName);
        }

        var stripped = ModAssemblyStripper.StripModule(
            module,
            input.Path,
            stripIl2Cpp: context.Backend == "il2cpp" && input.IsGame);

        acc.RawAssemblyBytes += rawLen;
        acc.StrippedAssemblyBytes += stripped.Bytes.Length;
        acc.StrippedIl2CppFields += stripped.FieldsRemoved;
        acc.StrippedIl2CppAttributes += stripped.AttributesRemoved;

        if (input.IsGame)
            acc.GameAssemblyCount++;
        else
            acc.BepInExAssemblyCount++;

        payloadEntries.Add(($"ref/{context.TargetFramework}/{fileName}", stripped.Bytes));
    }

    private static void WriteGameProps(string gamePropsPath, string backend, string packageId, string packageVersion)
    {
        var doc = new XDocument(
            new XComment(" Generated by sfm-tools mods sync; do not edit by hand. "),
            new XElement("Project",
                new XElement("PropertyGroup",
                    new XElement("ScriptingBackend", backend),
                    new XElement("GameRefsPackageId", packageId),
                    new XElement("GameRefsPackageVersion", packageVersion))));

        var bytes = ModRefsNupkgBuilder.SerializeXmlBytes(doc, omitDeclaration: true);
        FileOps.WriteAtomic(gamePropsPath, tempPath => File.WriteAllBytes(tempPath, bytes));
    }

    private struct PackAccumulator
    {
        public int GameAssemblyCount;
        public int BepInExAssemblyCount;
        public long RawAssemblyBytes;
        public long StrippedAssemblyBytes;
        public int PublicizedTypes;
        public int PublicizedFields;
        public int PublicizedMethods;
        public int StrippedIl2CppFields;
        public int StrippedIl2CppAttributes;
        public int XmlDocFiles;
        public int PolishPlanFiles;
        public int PolishCommentsMatched;
        public int PolishCommentsTotal;
    }
}
