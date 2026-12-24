using System.Buffers.Binary;
using System.Diagnostics;
using System.Reflection.PortableExecutable;
using System.Text.Json;
using System.Text.Json.Serialization;
using AssetRipper.Primitives;
using LibCpp2IL;
using LibCpp2IL.Logging;
using LibCpp2IL.Metadata;
using Microsoft.Extensions.Logging;
using Sfm.Common.Services;
using Sfm.Common.Services.Il2Cpp;

namespace Sfm.Il2Cpp.Services;

internal sealed class Il2CppExportService(ILogger<Il2CppExportService> logger)
{
    private static readonly JsonSerializerOptions BundleJsonOptions = new()
    {
        WriteIndented = false,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    private readonly ILogger<Il2CppExportService> _logger = logger;

    public Il2CppExportSummary Export(Il2CppExportOptions options)
    {
        var pePath = Path.GetFullPath(options.GameAssemblyPath);
        var metaPath = Path.GetFullPath(options.MetadataPath);
        var outDir = Path.GetFullPath(options.OutDir);

        if (!File.Exists(pePath))
            throw new FileNotFoundException($"Missing GameAssembly binary: '{pePath}'.", pePath);
        if (!File.Exists(metaPath))
            throw new FileNotFoundException($"Missing global-metadata.dat: '{metaPath}'.", metaPath);

        var prevWriter = LibLogger.Writer;
        LibLogger.Writer = new LoggerAdapter(_logger);
        try
        {
            var sw = Stopwatch.StartNew();
            var unityVersion = ResolveUnityVersion(options.UnityVersion, pePath, metaPath);
            _logger.LogInformation("Loading LibCpp2IL for Unity {UnityVersion}...", unityVersion);

            var ctx = LibCpp2IlContextBuilder.BuildFromFiles(pePath, metaPath, unityVersion);
            _logger.LogInformation(
                "Loaded LibCpp2IL in {ElapsedMs} ms (metadata v{MetaVersion}, {Types} types, {Methods} methods)",
                sw.ElapsedMilliseconds,
                ctx.Metadata.MetadataVersion,
                ctx.Metadata.TypeDefinitionCount,
                ctx.Metadata.MethodDefinitionCount);

            using var peStream = File.OpenRead(pePath);
            using var peReader = new PEReader(peStream);
            var imageBase = peReader.PEHeaders.PEHeader?.ImageBase ?? Il2CppSchema.DefaultImageBase;

            var namer = new Il2CppTypeNamer(ctx.Metadata, ctx.Binary);
            var collector = new KunaBundleCollector(ctx, namer, imageBase, peReader, _logger);

            var layout = collector.ComputeClassLayout();
            var (enums, fieldEnumTypes, qualifiedFieldEnums) = collector.CollectEnums();
            var rgctx = collector.CollectRgctx();
            var (methods, addresses) = collector.CollectMethods(rgctx);
            var (strings, metadata, metadataMethods) = collector.CollectMetadataUsages();

            var headerPath = Path.Combine(outDir, "types.h");
            new C99HeaderEmitter(ctx.Metadata, ctx.Binary, namer).Emit(headerPath, layout);

            var bundle = new KunaMetadataBundle
            {
                SchemaVersion = 1,
                MetadataVersion = ctx.Metadata.MetadataVersion,
                UnityVersion = unityVersion.ToString(),
                PointerSize = ctx.Binary.PointerSizeBytes,
                ImageBase = imageBase,
                ClassLayout = layout,
                Methods = methods,
                Addresses = addresses,
                Strings = strings,
                Metadata = metadata,
                MetadataMethods = metadataMethods,
                Enums = enums,
                FieldEnumTypes = fieldEnumTypes,
                QualifiedFieldEnumTypes = qualifiedFieldEnums,
                Rgctx = rgctx,
            };

            var jsonPath = Path.Combine(outDir, "kuna-metadata.json");
            FileOps.WriteAtomic(jsonPath, tempPath =>
            {
                using var fs = File.Create(tempPath);
                JsonSerializer.Serialize(fs, bundle, BundleJsonOptions);
            });

            SqliteBuildCounts? sqliteCounts = null;
            string? sqlitePath = null;
            if (options.EmitSqlite)
            {
                sqlitePath = Path.Combine(outDir, "il2cpp.sqlite");
                var pdataStarts = collector.CollectPePdataStarts();
                sqliteCounts = new Il2CppSqliteWriter(ctx.Metadata, ctx.Binary, namer, imageBase)
                    .Write(sqlitePath, bundle, pdataStarts);
            }

            var summary = new Il2CppExportSummary(
                OutDir: outDir,
                UnityVersion: unityVersion.ToString(),
                MetadataVersion: ctx.Metadata.MetadataVersion,
                ImageBaseHex: Il2CppSqliteWriter.FormatHex(unchecked((long)imageBase)),
                ClassLayout: layout,
                Assemblies: sqliteCounts?.Assemblies ?? ctx.Metadata.imageDefinitions.Length,
                Types: sqliteCounts?.Types ?? namer.TypeDefCount,
                GenericTypes: namer.GenericClassCount,
                Fields: sqliteCounts?.Fields ?? 0,
                Methods: sqliteCounts?.Methods ?? ctx.Metadata.methodDefs.Length,
                ScriptMethods: methods.Count,
                FunctionRanges: sqliteCounts?.FunctionRanges ?? Math.Max(0, addresses.Count - 1),
                Strings: strings.Count,
                Metadata: metadata.Count,
                MetadataMethods: metadataMethods.Count,
                Enums: enums.Count,
                FieldEnumTypes: fieldEnumTypes.Count,
                RgctxTables: rgctx.Count,
                TypesHBytes: new FileInfo(headerPath).Length,
                KunaMetadataJsonBytes: new FileInfo(jsonPath).Length,
                SqlitePath: sqlitePath);

            _logger.LogInformation(
                "Exported IL2CPP metadata to {OutDir} in {ElapsedMs} ms ({Types} types, {ScriptMethods} script_methods, {Strings} strings, {Rgctx} RGCTX tables)",
                outDir, sw.ElapsedMilliseconds, summary.Types, summary.ScriptMethods, summary.Strings, summary.RgctxTables);

            return summary;
        }
        finally
        {
            LibLogger.Writer = prevWriter;
        }
    }

    private UnityVersion ResolveUnityVersion(string? explicitVer, string pePath, string metaPath)
    {
        if (!string.IsNullOrWhiteSpace(explicitVer))
            return UnityVersion.Parse(explicitVer.Trim());

        var dataDirs = new List<string>();
        if (Path.GetDirectoryName(metaPath) is { } metaDir)
            dataDirs.Add(Path.GetFullPath(Path.Combine(metaDir, "..", "..")));

        var peDir = Path.GetDirectoryName(pePath);
        if (peDir is not null)
        {
            foreach (var d in Directory.EnumerateDirectories(peDir, "*_Data"))
                dataDirs.Add(d);
        }

        foreach (var dataDir in dataDirs.Distinct(StringComparer.Ordinal))
        {
            var ggmPath = Path.Combine(dataDir, "globalgamemanagers");
            if (TryReadUnityVersion(ggmPath, () => LibCpp2IlMain.GetVersionFromGlobalGameManagers(File.ReadAllBytes(ggmPath)), out var ver))
                return ver;

            var dataPath = Path.Combine(dataDir, "data.unity3d");
            if (TryReadUnityVersion(dataPath, () =>
                {
                    using var stream = File.OpenRead(dataPath);
                    return LibCpp2IlMain.GetVersionFromDataUnity3D(stream);
                }, out ver))
            {
                return ver;
            }
        }

        if (peDir is not null)
        {
            var playerPath = Path.Combine(peDir, "UnityPlayer.dll");
            if (File.Exists(playerPath))
            {
                try
                {
                    var fvi = FileVersionInfo.GetVersionInfo(playerPath);
                    if (fvi.FileMajorPart > 0)
                        return new UnityVersion((ushort)fvi.FileMajorPart, (ushort)fvi.FileMinorPart, (ushort)fvi.FileBuildPart);
                }
                catch (Exception ex)
                {
                    _logger.LogDebug(ex, "Could not read Unity version from {PlayerPath}", playerPath);
                }
            }
        }

        var hdr = new byte[8];
        int hdrRead;
        using (var mfs = File.OpenRead(metaPath))
            hdrRead = mfs.ReadAtLeast(hdr, hdr.Length, throwOnEndOfStream: false);
        var mv = hdrRead >= 8 && Il2CppMetadata.HasMetadataHeader(hdr)
            ? BinaryPrimitives.ReadInt32LittleEndian(hdr.AsSpan(4, 4))
            : 29;
        return mv switch
        {
            <= 24 => new UnityVersion(2019, 4, 34, UnityVersionType.Final, 1),
            27 => new UnityVersion(2020, 3, 17, UnityVersionType.Final, 1),
            29 => new UnityVersion(2022, 1, 24, UnityVersionType.Final, 1),
            31 => new UnityVersion(2022, 3, 62, UnityVersionType.Final, 2),
            >= 112 => new UnityVersion(6000, 7, 0, UnityVersionType.Final, 1),
            >= 108 => new UnityVersion(6000, 6, 0, UnityVersionType.Beta, 1),
            >= 106 => new UnityVersion(6000, 5, 0, UnityVersionType.Alpha, 6),
            _ => new UnityVersion(6000, 3, 30, UnityVersionType.Final, 1),
        };
    }

    private bool TryReadUnityVersion(string path, Func<UnityVersion> reader, out UnityVersion version)
    {
        version = default;
        if (!File.Exists(path))
            return false;
        try
        {
            var parsed = reader();
            if (parsed.Major > 0)
            {
                version = parsed;
                return true;
            }
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Could not read Unity version from {Path}", path);
        }

        return false;
    }

    private sealed class LoggerAdapter(ILogger logger) : LogWriter
    {
        private readonly ILogger _logger = logger;

        public override void Info(string message) => _logger.LogDebug("{Message}", message.TrimEnd());
        public override void Warn(string message) => _logger.LogWarning("{Message}", message.TrimEnd());
        public override void Error(string message) => _logger.LogError("{Message}", message.TrimEnd());
        public override void Verbose(string message) => _logger.LogTrace("{Message}", message.TrimEnd());
    }
}
