using System.Xml;
using System.Xml.Linq;
using JetBrains.Annotations;
using Microsoft.Extensions.Logging;
using Sfm.Common.Services;

namespace Sfm.Tools.Services.Reconstruction;

[UsedImplicitly(ImplicitUseTargetFlags.WithMembers)]
public sealed record CsprojRetargetResult(
    string ProjectPath,
    string Assembly,
    string TargetFramework,
    int ReferencesWritten);

public interface ICsprojRetargeter
{
    CsprojRetargetResult Retarget(
        string projectPath,
        string referenceDir,
        string? assemblyName = null,
        string? hintBaseDir = null,
        string targetFramework = "net10.0");
}

public sealed class CsprojRetargeter(ILogger<CsprojRetargeter> logger) : ICsprojRetargeter
{
    private readonly ILogger<CsprojRetargeter> _logger = logger;

    public CsprojRetargetResult Retarget(
        string projectPath,
        string referenceDir,
        string? assemblyName = null,
        string? hintBaseDir = null,
        string targetFramework = "net10.0")
    {
        var fullProjectPath = Path.GetFullPath(projectPath);
        if (!File.Exists(fullProjectPath))
            throw new FileNotFoundException($"Project file not found: '{fullProjectPath}'.", fullProjectPath);

        var fullRefDir = Path.GetFullPath(referenceDir);
        if (!Directory.Exists(fullRefDir))
            throw new DirectoryNotFoundException($"Reference directory not found: '{fullRefDir}'.");

        var resolvedAssembly = string.IsNullOrWhiteSpace(assemblyName)
            ? Path.GetFileNameWithoutExtension(fullProjectPath)
            : assemblyName.Trim();
        var fullHintBaseDir = Path.GetFullPath(
            string.IsNullOrWhiteSpace(hintBaseDir)
                ? Path.GetDirectoryName(fullProjectPath)!
                : hintBaseDir);
        var resolvedTfm = string.IsNullOrWhiteSpace(targetFramework) ? "net10.0" : targetFramework.Trim();

        var doc = XDocument.Load(fullProjectPath, LoadOptions.None);
        var root = doc.Root ?? throw new InvalidDataException($"Project XML has no root element: '{fullProjectPath}'.");
        var ns = root.Name.Namespace;

        var outputTypes = root.Descendants()
            .Where(e => string.Equals(e.Name.LocalName, "OutputType", StringComparison.OrdinalIgnoreCase))
            .ToList();
        foreach (var elem in outputTypes)
            elem.Value = "Library";

        var targetFrameworks = root.Descendants()
            .Where(e => string.Equals(e.Name.LocalName, "TargetFramework", StringComparison.OrdinalIgnoreCase))
            .ToList();
        foreach (var elem in targetFrameworks)
            elem.Value = resolvedTfm;

        if (outputTypes.Count == 0 || targetFrameworks.Count == 0)
        {
            var propGroup = root.Elements()
                .FirstOrDefault(e => string.Equals(e.Name.LocalName, "PropertyGroup", StringComparison.OrdinalIgnoreCase));
            if (propGroup is null)
            {
                propGroup = new XElement(ns + "PropertyGroup");
                root.AddFirst(propGroup);
            }

            if (outputTypes.Count == 0)
                propGroup.Add(new XElement(ns + "OutputType", "Library"));
            if (targetFrameworks.Count == 0)
                propGroup.Add(new XElement(ns + "TargetFramework", resolvedTfm));
        }

        foreach (var itemGroup in root.Elements()
                     .Where(e => string.Equals(e.Name.LocalName, "ItemGroup", StringComparison.OrdinalIgnoreCase))
                     .ToList())
        {
            var refElements = itemGroup.Elements()
                .Where(c => string.Equals(c.Name.LocalName, "Reference", StringComparison.OrdinalIgnoreCase))
                .ToList();
            if (refElements.Count == 0)
                continue;

            foreach (var refElem in refElements)
                refElem.Remove();

            if (!itemGroup.HasElements)
                itemGroup.Remove();
        }

        var refGroup = new XElement(ns + "ItemGroup");
        var referencesWritten = 0;

        foreach (var dll in Directory.EnumerateFiles(fullRefDir, "*.dll")
                     .OrderBy(Path.GetFileName, StringComparer.Ordinal))
        {
            var stem = Path.GetFileNameWithoutExtension(dll);
            if (IsSkippedReference(stem, resolvedAssembly))
                continue;

            var hintPath = PathSafety.GetRelativeUnixPath(fullHintBaseDir, dll);
            refGroup.Add(new XElement(
                ns + "Reference",
                new XAttribute("Include", stem),
                new XElement(ns + "HintPath", hintPath)));
            referencesWritten++;
        }

        root.Add(refGroup);

        FileOps.WriteAtomic(fullProjectPath, tempPath =>
        {
            using var stream = new FileStream(tempPath, FileMode.Create, FileAccess.Write, FileShare.None);
            using var writer = new StreamWriter(stream, FileOps.Utf8NoBom);
            var settings = new XmlWriterSettings
            {
                OmitXmlDeclaration = true,
                Indent = true,
                IndentChars = "  ",
                NewLineChars = "\n",
                Encoding = FileOps.Utf8NoBom,
            };
            using (var xmlWriter = XmlWriter.Create(writer, settings))
            {
                doc.Save(xmlWriter);
            }

            writer.Write('\n');
        });

        _logger.LogDebug(
            "Retargeted {Project} ({Assembly}) to {TargetFramework} with {Count} references",
            fullProjectPath, resolvedAssembly, resolvedTfm, referencesWritten);

        return new CsprojRetargetResult(fullProjectPath, resolvedAssembly, resolvedTfm, referencesWritten);
    }

    private static bool IsSkippedReference(string stem, string targetAssembly) =>
        string.Equals(stem, targetAssembly, StringComparison.OrdinalIgnoreCase) ||
        string.Equals(stem, "mscorlib", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(stem, "netstandard", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(stem, "System", StringComparison.OrdinalIgnoreCase) ||
        stem.StartsWith("System.", StringComparison.OrdinalIgnoreCase) ||
        stem.StartsWith("Mono.", StringComparison.OrdinalIgnoreCase);
}
