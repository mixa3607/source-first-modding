#nullable enable

using System.IO.Compression;
using System.Security;
using System.Text;
using System.Text.RegularExpressions;
using AsmResolver;
using AsmResolver.DotNet;
using AsmResolver.DotNet.Builder;
using AsmResolver.DotNet.Signatures;
using YamlDotNet.RepresentationModel;

namespace PackRefsPoc;

internal static class Program
{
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

    private static int Main(string[] args)
    {
        if (args.Length < 1)
        {
            Console.Error.WriteLine("Usage: PackRefsPoc <sfm-repo-path> [--output <dir>] [--no-bepinex] [--keep-il2cpp-internals]");
            return 1;
        }

        string repoPath = Path.GetFullPath(args[0]);
        string outputDir = Path.GetFullPath("./output");
        bool includeBepInEx = true;
        bool stripIl2CppInternals = true;

        for (int i = 1; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--output" when i + 1 < args.Length:
                    outputDir = Path.GetFullPath(args[++i]);
                    break;
                case "--no-bepinex":
                    includeBepInEx = false;
                    break;
                case "--keep-il2cpp-internals":
                    stripIl2CppInternals = false;
                    break;
                default:
                    Console.Error.WriteLine($"Unknown argument: {args[i]}");
                    return 1;
            }
        }

        string gameYamlPath = Path.Combine(repoPath, "game.yaml");
        if (!File.Exists(gameYamlPath))
        {
            Console.Error.WriteLine($"game.yaml not found at {gameYamlPath}");
            return 1;
        }

        GameMeta meta = ReadGameYaml(repoPath, gameYamlPath);
        string tfm = meta.Backend == "mono" ? "netstandard2.1" : "net6.0";
        string packageId = $"Sfm.GameRefs.{SanitizeIdentifier(meta.Name)}";
        string packageVersion = NormalizeSemVer(meta.Version);

        string gameDllsDir = meta.Backend == "mono"
            ? Path.Combine(repoPath, "original", "files", meta.DataDir, "Managed")
            : Path.Combine(repoPath, "extracted", "bepinex-libs", "output", "interop");

        string bepInExCoreDir = Path.Combine(repoPath, "extracted", "bepinex-libs", "output", "core");

        if (!Directory.Exists(gameDllsDir))
        {
            Console.Error.WriteLine($"Game DLL directory not found: {gameDllsDir}");
            return 1;
        }

        var inputs = new List<(string Path, string Category)>();
        foreach (string dll in Directory.GetFiles(gameDllsDir, "*.dll").OrderBy(p => p, StringComparer.OrdinalIgnoreCase))
        {
            string stem = Path.GetFileNameWithoutExtension(dll);
            if (meta.Backend == "mono" && IsMonoBcl(stem))
                continue;
            inputs.Add((dll, "game"));
        }

        if (includeBepInEx && Directory.Exists(bepInExCoreDir))
        {
            foreach (string dll in Directory.GetFiles(bepInExCoreDir, "*.dll").OrderBy(p => p, StringComparer.OrdinalIgnoreCase))
            {
                string stem = Path.GetFileNameWithoutExtension(dll);
                if (!BepInExCoreWhitelist.Contains(stem))
                    continue;
                inputs.Add((dll, "bepinex"));
            }
        }

        Directory.CreateDirectory(outputDir);
        string suffix = includeBepInEx ? "" : ".game-only";
        if (!stripIl2CppInternals && meta.Backend == "il2cpp")
            suffix += ".raw-il2cpp";
        string nupkgPath = Path.Combine(outputDir, $"{packageId}.{packageVersion}{suffix}.nupkg");

        long rawBytesTotal = 0;
        long strippedBytesTotal = 0;
        long gameRawBytes = 0;
        long gameStrippedBytes = 0;
        long bepRawBytes = 0;
        long bepStrippedBytes = 0;
        int strippedFieldsTotal = 0;
        int strippedAttrsTotal = 0;
        var perFileStats = new List<(string Name, string Category, long Raw, long Stripped)>();

        if (File.Exists(nupkgPath))
            File.Delete(nupkgPath);

        using (var fs = File.Create(nupkgPath))
        using (var zip = new ZipArchive(fs, ZipArchiveMode.Create, leaveOpen: false))
        {
            WriteTextEntry(zip, "[Content_Types].xml", BuildContentTypesXml());
            WriteTextEntry(zip, "_rels/.rels", BuildRelsXml(packageId));
            WriteTextEntry(zip, $"{packageId}.nuspec", BuildNuspecXml(packageId, packageVersion, meta, tfm));

            var seenNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var (dllPath, category) in inputs)
            {
                string fileName = Path.GetFileName(dllPath);
                if (!seenNames.Add(fileName))
                    continue;

                long rawLen = new FileInfo(dllPath).Length;
                (byte[] strippedBytes, int fieldsRemoved, int attrsRemoved) = StripAssembly(
                    dllPath,
                    stripIl2Cpp: meta.Backend == "il2cpp" && category == "game" && stripIl2CppInternals);

                rawBytesTotal += rawLen;
                strippedBytesTotal += strippedBytes.Length;
                strippedFieldsTotal += fieldsRemoved;
                strippedAttrsTotal += attrsRemoved;

                if (category == "game")
                {
                    gameRawBytes += rawLen;
                    gameStrippedBytes += strippedBytes.Length;
                }
                else
                {
                    bepRawBytes += rawLen;
                    bepStrippedBytes += strippedBytes.Length;
                }

                perFileStats.Add((fileName, category, rawLen, strippedBytes.Length));
                WriteBytesEntry(zip, $"ref/{tfm}/{fileName}", strippedBytes);
            }
        }

        long nupkgBytes = new FileInfo(nupkgPath).Length;
        Console.WriteLine($"=== {Path.GetFileName(repoPath)} ({meta.Name} {meta.Version} | {meta.Backend} / {tfm}) ===");
        Console.WriteLine($"  Package:      {Path.GetFileName(nupkgPath)}");
        Console.WriteLine($"  Assemblies:   {perFileStats.Count} ({perFileStats.Count(x => x.Category == "game")} game, {perFileStats.Count(x => x.Category == "bepinex")} bepinex)");
        Console.WriteLine($"  Game DLLs:    {FormatBytes(gameRawBytes)} -> {FormatBytes(gameStrippedBytes)} stripped");
        if (includeBepInEx)
            Console.WriteLine($"  BepInEx DLLs: {FormatBytes(bepRawBytes)} -> {FormatBytes(bepStrippedBytes)} stripped");
        Console.WriteLine($"  Total DLLs:   {FormatBytes(rawBytesTotal)} -> {FormatBytes(strippedBytesTotal)} stripped");
        if (meta.Backend == "il2cpp" && stripIl2CppInternals)
            Console.WriteLine($"  IL2CPP clean: removed {strippedFieldsTotal:N0} Native*InfoPtr fields, {strippedAttrsTotal:N0} noise attrs");
        Console.WriteLine($"  .nupkg size:  {FormatBytes(nupkgBytes)}");
        Console.WriteLine("  Top 8 largest stripped DLLs:");
        foreach (var item in perFileStats.OrderByDescending(x => x.Stripped).Take(8))
        {
            Console.WriteLine($"    {item.Name,-42} {FormatBytes(item.Raw),9} -> {FormatBytes(item.Stripped),9} [{item.Category}]");
        }

        return 0;
    }

    private static bool IsMonoBcl(string assemblyName)
    {
        if (MonoBclExact.Contains(assemblyName))
            return true;
        foreach (string prefix in MonoBclPrefixes)
        {
            if (assemblyName.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    private static (byte[] Bytes, int FieldsRemoved, int AttrsRemoved) StripAssembly(string dllPath, bool stripIl2Cpp)
    {
        ModuleDefinition module = ModuleDefinition.FromFile(dllPath);
        module.Resources.Clear();
        module.DebugData.Clear();

        int fieldsRemoved = 0;
        int attrsRemoved = 0;

        if (stripIl2Cpp)
        {
            attrsRemoved += RemoveNoiseAttributes(module.CustomAttributes);
            if (module.Assembly is not null)
                attrsRemoved += RemoveNoiseAttributes(module.Assembly.CustomAttributes);
        }

        foreach (TypeDefinition type in module.GetAllTypes())
        {
            if (stripIl2Cpp)
                attrsRemoved += RemoveNoiseAttributes(type.CustomAttributes);

            for (int i = type.Methods.Count - 1; i >= 0; i--)
            {
                MethodDefinition method = type.Methods[i];
                method.CilMethodBody = null;
                method.NativeMethodBody = null;

                if (stripIl2Cpp)
                {
                    attrsRemoved += RemoveNoiseAttributes(method.CustomAttributes);
                    foreach (ParameterDefinition paramDef in method.ParameterDefinitions)
                        attrsRemoved += RemoveNoiseAttributes(paramDef.CustomAttributes);
                }
            }

            for (int i = type.Fields.Count - 1; i >= 0; i--)
            {
                FieldDefinition field = type.Fields[i];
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
                foreach (PropertyDefinition prop in type.Properties)
                    attrsRemoved += RemoveNoiseAttributes(prop.CustomAttributes);
                foreach (EventDefinition ev in type.Events)
                    attrsRemoved += RemoveNoiseAttributes(ev.CustomAttributes);
            }
        }

        EnsureReferenceAssemblyAttribute(module);

        var bag = new DiagnosticBag();
        var imageBuilder = new ManagedPEImageBuilder(bag);
        var peImage = imageBuilder.CreateImage(module);
        if (peImage.HasFailed)
        {
            string errors = string.Join("; ", bag.Exceptions.Select(e => e.Message));
            throw new InvalidOperationException($"Failed to build stripped PE for {dllPath}: {errors}");
        }

        using var ms = new MemoryStream();
        var fileBuilder = new AsmResolver.PE.Builder.ManagedPEFileBuilder();
        fileBuilder.CreateFile(peImage.ConstructedImage!).Write(ms);
        return (ms.ToArray(), fieldsRemoved, attrsRemoved);
    }

    private static int RemoveNoiseAttributes(IList<CustomAttribute> attributes)
    {
        int removed = 0;
        for (int i = attributes.Count - 1; i >= 0; i--)
        {
            string? attrTypeName = attributes[i].Constructor?.DeclaringType?.Name?.Value;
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

        bool alreadyHas = module.Assembly.CustomAttributes.Any(a =>
            a.Constructor?.DeclaringType?.FullName == "System.Runtime.CompilerServices.ReferenceAssemblyAttribute");
        if (alreadyHas)
            return;

        IResolutionScope? corLibScope = module.CorLibTypeFactory.CorLibScope;
        if (corLibScope is null)
            return;

        var attrTypeRef = new TypeReference(
            module,
            corLibScope,
            "System.Runtime.CompilerServices",
            "ReferenceAssemblyAttribute");

        var ctorSig = MethodSignature.CreateInstance(module.CorLibTypeFactory.Void);
        var ctorRef = new MemberReference(attrTypeRef, ".ctor", ctorSig);
        var customAttr = new CustomAttribute(ctorRef, new CustomAttributeSignature());
        module.Assembly.CustomAttributes.Add(customAttr);
    }

    private static void WriteTextEntry(ZipArchive zip, string entryName, string content)
    {
        WriteBytesEntry(zip, entryName, Encoding.UTF8.GetBytes(content));
    }

    private static void WriteBytesEntry(ZipArchive zip, string entryName, byte[] data)
    {
        ZipArchiveEntry entry = zip.CreateEntry(entryName, CompressionLevel.Optimal);
        entry.LastWriteTime = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
        using Stream stream = entry.Open();
        stream.Write(data, 0, data.Length);
    }

    private static string BuildContentTypesXml() =>
        """
        <?xml version="1.0" encoding="utf-8"?>
        <Types xmlns="http://schemas.openxmlformats.org/package/2006/content-types">
          <Default Extension="rels" ContentType="application/vnd.openxmlformats-package.relationships+xml" />
          <Default Extension="nuspec" ContentType="application/octet" />
          <Default Extension="dll" ContentType="application/octet" />
        </Types>
        """;

    private static string BuildRelsXml(string packageId) =>
        $"""
        <?xml version="1.0" encoding="utf-8"?>
        <Relationships xmlns="http://schemas.openxmlformats.org/package/2006/relationships">
          <Relationship Type="http://schemas.microsoft.com/packaging/2010/07/manifest" Target="/{SecurityElement.Escape(packageId)}.nuspec" Id="R1" />
        </Relationships>
        """;

    private static string BuildNuspecXml(string id, string version, GameMeta meta, string tfm) =>
        $"""
        <?xml version="1.0" encoding="utf-8"?>
        <package xmlns="http://schemas.microsoft.com/packaging/2013/05/nuspec.xsd">
          <metadata>
            <id>{SecurityElement.Escape(id)}</id>
            <version>{SecurityElement.Escape(version)}</version>
            <authors>SFM</authors>
            <description>Stripped compile-time reference assemblies for {SecurityElement.Escape(meta.Name)} ({SecurityElement.Escape(meta.Backend)} / {tfm}).</description>
            <dependencies>
              <group targetFramework="{tfm}" />
            </dependencies>
          </metadata>
        </package>
        """;

    private static GameMeta ReadGameYaml(string repoPath, string yamlPath)
    {
        using var reader = new StreamReader(yamlPath);
        var yaml = new YamlStream();
        yaml.Load(reader);
        var root = (YamlMappingNode)yaml.Documents[0].RootNode;
        var game = (YamlMappingNode)root.Children[new YamlScalarNode("game")];

        string GetScalar(string key, string fallback = "")
        {
            var k = new YamlScalarNode(key);
            return game.Children.TryGetValue(k, out YamlNode? node) && node is YamlScalarNode s && s.Value is not null
                ? s.Value
                : fallback;
        }

        string name = GetScalar("name", Path.GetFileName(repoPath));
        string version = GetScalar("version", "1.0.0");
        string dataDir = GetScalar("dataDir", "");
        string backend = GetScalar("scriptingBackend", "");
        if (string.IsNullOrWhiteSpace(backend))
        {
            backend = Directory.Exists(Path.Combine(repoPath, "extracted", "bepinex-libs", "output", "interop"))
                ? "il2cpp"
                : "mono";
        }

        return new GameMeta(name, version, dataDir, backend.ToLowerInvariant());
    }

    private static string SanitizeIdentifier(string name)
    {
        string cleaned = Regex.Replace(name, @"[^A-Za-z0-9_.-]+", "");
        return string.IsNullOrWhiteSpace(cleaned) ? "Game" : cleaned;
    }

    private static string NormalizeSemVer(string rawVersion)
    {
        string trimmed = rawVersion.Trim();
        // Split optional prerelease suffix
        string main = trimmed;
        string? pre = null;
        int dash = trimmed.IndexOf('-');
        if (dash >= 0)
        {
            main = trimmed[..dash];
            pre = trimmed[(dash + 1)..];
        }

        string[] parts = main.Split('.', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 1 && parts[0].All(char.IsDigit))
        {
            // Single integer build number like "109098311" -> "0.0.109098311"
            main = $"0.0.{parts[0]}";
        }
        else if (parts.Length == 2 && parts.All(p => p.All(char.IsDigit)))
        {
            main = $"{parts[0]}.{parts[1]}.0";
        }
        else if (parts.Length >= 3 && parts.Take(3).All(p => p.All(char.IsDigit)))
        {
            main = string.Join('.', parts.Take(3));
        }
        else
        {
            main = "1.0.0";
        }

        return string.IsNullOrWhiteSpace(pre) ? main : $"{main}-{Regex.Replace(pre, @"[^A-Za-z0-9.-]+", "")}";
    }

    private static string FormatBytes(long bytes) =>
        bytes switch
        {
            >= 1024 * 1024 => $"{bytes / (1024.0 * 1024.0):0.00} MB",
            >= 1024 => $"{bytes / 1024.0:0.0} KB",
            _ => $"{bytes} B",
        };

    private sealed record GameMeta(string Name, string Version, string DataDir, string Backend);
}
