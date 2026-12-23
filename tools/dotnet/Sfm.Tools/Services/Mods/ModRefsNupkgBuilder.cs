using System.Globalization;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;
using Sfm.Common.Services;

namespace Sfm.Tools.Services.Mods;

internal static partial class ModRefsNupkgBuilder
{
    private static readonly DateTimeOffset DeterministicTimestamp = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

    private static readonly XNamespace ContentTypesNs = "http://schemas.openxmlformats.org/package/2006/content-types";
    private static readonly XNamespace RelationshipsNs = "http://schemas.openxmlformats.org/package/2006/relationships";
    private static readonly XNamespace NuspecNs = "http://schemas.microsoft.com/packaging/2013/05/nuspec.xsd";

    [GeneratedRegex(@"[^A-Za-z0-9_.-]+")]
    private static partial Regex NonIdentifierCharsRegex();

    [GeneratedRegex(@"\.{2,}")]
    private static partial Regex ConsecutiveDotsRegex();

    [GeneratedRegex(@"[^A-Za-z0-9-]+")]
    private static partial Regex NonPrereleaseCharsRegex();

    public static string BuildPackageId(string? gameName, string repoRoot)
    {
        var raw = string.IsNullOrWhiteSpace(gameName) ? Path.GetFileName(repoRoot) : gameName;
        var cleaned = NonIdentifierCharsRegex().Replace(raw, "");
        cleaned = ConsecutiveDotsRegex().Replace(cleaned, ".").Trim('.', '-');
        return $"Sfm.GameRefs.{(string.IsNullOrWhiteSpace(cleaned) ? "Game" : cleaned)}";
    }

    public static string BuildPackageVersion(string? rawGameVersion, string contentHash8)
    {
        var trimmed = (rawGameVersion ?? "").Trim();
        // Strip optional SemVer +build metadata before parsing core/prerelease segments.
        var plus = trimmed.IndexOf('+');
        if (plus >= 0)
            trimmed = trimmed[..plus];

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

        if (parts.Length == 1 && TryParseNonNegativeInt(parts[0], out var singleNum))
        {
            coreVersion = $"0.0.{singleNum}";
        }
        else if (parts.Length == 2
                 && TryParseNonNegativeInt(parts[0], out var maj2)
                 && TryParseNonNegativeInt(parts[1], out var min2))
        {
            coreVersion = $"{maj2}.{min2}.0";
        }
        else if (parts.Length >= 3
                 && TryParseNonNegativeInt(parts[0], out var maj3)
                 && TryParseNonNegativeInt(parts[1], out var min3)
                 && TryParseNonNegativeInt(parts[2], out var pat3))
        {
            coreVersion = $"{maj3}.{min3}.{pat3}";
        }
        else
        {
            coreVersion = "0.0.0";
            if (!string.IsNullOrWhiteSpace(main))
            {
                var sanitized = SanitizePrereleaseSegment("v" + main);
                if (!string.IsNullOrEmpty(sanitized))
                    preSegments.Add(sanitized);
            }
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

        // Single alphanumeric segment (`sfm<sha8>`) avoids SemVer 2.0 leading-zero errors on all-digit hashes.
        preSegments.Add($"sfm{contentHash8}");
        return $"{coreVersion}-{string.Join('.', preSegments)}";
    }

    public static string ComputePayloadHash(List<(string EntryName, byte[] Data)> entries)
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

    public static void AddPublicizedBuildAssets(
        List<(string EntryName, byte[] Data)> payloadEntries,
        string packageId,
        IEnumerable<string> publicizedAssemblies)
    {
        payloadEntries.Add((
            $"build/{packageId}.props",
            SerializeXmlBytes(BuildIgnoresAccessChecksProps(publicizedAssemblies), omitDeclaration: true)));
        payloadEntries.Add((
            $"build/{packageId}.targets",
            SerializeXmlBytes(BuildIgnoresAccessChecksTargets(), omitDeclaration: true)));
        payloadEntries.Add((
            "build/Sfm.IgnoresAccessChecksToAttribute.g.cs",
            FileOps.Utf8NoBom.GetBytes(BuildIgnoresAccessChecksAttrSource())));
    }

    public static void WritePackage(
        string nupkgPath,
        string packageId,
        string packageVersion,
        ModRefsContext context,
        bool publicized,
        List<(string EntryName, byte[] Data)> payloadEntries)
    {
        FileOps.WriteAtomic(nupkgPath, tempPath =>
        {
            using var fs = File.Create(tempPath);
            using var zip = new ZipArchive(fs, ZipArchiveMode.Create, leaveOpen: false);

            WriteBytesEntry(zip, "[Content_Types].xml", SerializeXmlBytes(BuildContentTypesXml(), omitDeclaration: false));
            WriteBytesEntry(zip, "_rels/.rels", SerializeXmlBytes(BuildRelsXml(packageId), omitDeclaration: false));
            WriteBytesEntry(
                zip,
                $"{packageId}.nuspec",
                SerializeXmlBytes(BuildNuspecXml(packageId, packageVersion, context, publicized), omitDeclaration: false));

            foreach (var (entryName, data) in payloadEntries)
                WriteBytesEntry(zip, entryName, data);
        });
    }

    public static List<string> CleanStalePackages(string outputDir, string packageId, string keepFileName)
    {
        var removed = new List<string>();
        foreach (var existing in Directory.GetFiles(outputDir, $"{packageId}.*.nupkg").OrderBy(p => p, StringComparer.OrdinalIgnoreCase))
        {
            if (string.Equals(Path.GetFileName(existing), keepFileName, StringComparison.OrdinalIgnoreCase))
                continue;

            File.Delete(existing);
            removed.Add(Path.GetFileName(existing));
        }

        return removed;
    }

    public static byte[] SerializeXmlBytes(XDocument document, bool omitDeclaration)
    {
        using var ms = new MemoryStream();
        using (var writer = XmlWriter.Create(ms, new XmlWriterSettings
        {
            Encoding = FileOps.Utf8NoBom,
            Indent = true,
            IndentChars = "  ",
            NewLineChars = "\n",
            OmitXmlDeclaration = omitDeclaration,
        }))
        {
            document.Save(writer);
        }

        ms.WriteByte((byte)'\n');
        return ms.ToArray();
    }

    private static bool TryParseNonNegativeInt(string raw, out int value) =>
        int.TryParse(raw, NumberStyles.None, CultureInfo.InvariantCulture, out value);

    private static string SanitizePrereleaseSegment(string segment)
    {
        var cleaned = NonPrereleaseCharsRegex().Replace(segment, "");
        if (cleaned.Length == 0)
            return "";

        if (cleaned.All(char.IsAsciiDigit) && cleaned.Length > 1 && cleaned[0] == '0')
            cleaned = cleaned.TrimStart('0');

        return cleaned.Length == 0 ? "0" : cleaned;
    }

    private static XDocument BuildIgnoresAccessChecksProps(IEnumerable<string> assemblyNames)
    {
        var attributes = assemblyNames
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(x => x, StringComparer.OrdinalIgnoreCase)
            .Select(asm => new XElement(
                "AssemblyAttribute",
                new XAttribute("Include", "System.Runtime.CompilerServices.IgnoresAccessChecksToAttribute"),
                new XElement("_Parameter1", asm)));

        return new XDocument(new XElement("Project", new XElement("ItemGroup", attributes)));
    }

    private static XDocument BuildIgnoresAccessChecksTargets()
    {
        return new XDocument(
            new XElement("Project",
                new XElement("Target",
                    new XAttribute("Name", "CopySfmIgnoresAccessChecksToAttribute"),
                    new XAttribute("BeforeTargets", "CoreCompile"),
                    new XElement("PropertyGroup",
                        new XElement("_SfmIgnoresAttrFile", "$(IntermediateOutputPath)Sfm.IgnoresAccessChecksToAttribute.g.cs")),
                    new XElement("Copy",
                        new XAttribute("SourceFiles", "$(MSBuildThisFileDirectory)Sfm.IgnoresAccessChecksToAttribute.g.cs"),
                        new XAttribute("DestinationFiles", "$(_SfmIgnoresAttrFile)"),
                        new XAttribute("SkipUnchangedFiles", "true")),
                    new XElement("ItemGroup",
                        new XElement("Compile", new XAttribute("Include", "$(_SfmIgnoresAttrFile)")),
                        new XElement("FileWrites", new XAttribute("Include", "$(_SfmIgnoresAttrFile)"))))));
    }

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

    private static XDocument BuildContentTypesXml() =>
        new(
            new XDeclaration("1.0", "utf-8", null),
            new XElement(ContentTypesNs + "Types",
                MakeDefaultContentType("rels", "application/vnd.openxmlformats-package.relationships+xml"),
                MakeDefaultContentType("nuspec", "application/octet"),
                MakeDefaultContentType("dll", "application/octet"),
                MakeDefaultContentType("xml", "application/octet"),
                MakeDefaultContentType("props", "application/octet"),
                MakeDefaultContentType("targets", "application/octet"),
                MakeDefaultContentType("cs", "application/octet")));

    private static XElement MakeDefaultContentType(string ext, string contentType) =>
        new(ContentTypesNs + "Default",
            new XAttribute("Extension", ext),
            new XAttribute("ContentType", contentType));

    private static XDocument BuildRelsXml(string packageId) =>
        new(
            new XDeclaration("1.0", "utf-8", null),
            new XElement(RelationshipsNs + "Relationships",
                new XElement(RelationshipsNs + "Relationship",
                    new XAttribute("Type", "http://schemas.microsoft.com/packaging/2010/07/manifest"),
                    new XAttribute("Target", $"/{packageId}.nuspec"),
                    new XAttribute("Id", "R1"))));

    private static XDocument BuildNuspecXml(string id, string version, ModRefsContext context, bool publicized) =>
        new(
            new XDeclaration("1.0", "utf-8", null),
            new XElement(NuspecNs + "package",
                new XElement(NuspecNs + "metadata",
                    new XElement(NuspecNs + "id", id),
                    new XElement(NuspecNs + "version", version),
                    new XElement(NuspecNs + "authors", "SFM"),
                    new XElement(
                        NuspecNs + "description",
                        $"Stripped compile-time reference assemblies for {context.Game.Name} ({context.Backend} / {context.TargetFramework}{(publicized ? ", publicized" : "")})."),
                    new XElement(NuspecNs + "dependencies",
                        new XElement(NuspecNs + "group",
                            new XAttribute("targetFramework", context.TargetFramework))))));

    private static void WriteBytesEntry(ZipArchive zip, string entryName, byte[] data)
    {
        var entry = zip.CreateEntry(entryName, CompressionLevel.Optimal);
        entry.LastWriteTime = DeterministicTimestamp;
        using var stream = entry.Open();
        stream.Write(data, 0, data.Length);
    }
}
