using System.Xml;
using System.Xml.Linq;
using JetBrains.Annotations;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.Extensions.Logging;
using Sfm.Common.Services;
using Sfm.Tools.Services.Roslyn;

namespace Sfm.Tools.Services.Reconstruction;

[UsedImplicitly(ImplicitUseTargetFlags.WithMembers)]
public sealed record CsprojRetargetResult(
    string ProjectPath,
    string Assembly,
    string TargetFramework,
    int ReferencesWritten);

public sealed class CsprojRetargeter(ILogger<CsprojRetargeter> logger)
{
    private const string TargetFramework = "net10.0";

    private readonly ILogger<CsprojRetargeter> _logger = logger;

    public CsprojRetargetResult Retarget(
        string projectPath,
        string referenceDir,
        string? assemblyName = null,
        string? hintBaseDir = null,
        bool cleanGenerated = false)
    {
        var fullProjectPath = Path.GetFullPath(projectPath);
        if (!File.Exists(fullProjectPath))
            throw new FileNotFoundException($"Project file not found: '{fullProjectPath}'.", fullProjectPath);

        var fullRefDir = Path.GetFullPath(referenceDir);
        if (!Directory.Exists(fullRefDir))
            throw new DirectoryNotFoundException($"Reference directory not found: '{fullRefDir}'.");

        var projectDir = Path.GetDirectoryName(fullProjectPath)!;
        if (cleanGenerated)
            CleanGeneratedSources(projectDir);

        var resolvedAssembly = string.IsNullOrWhiteSpace(assemblyName)
            ? Path.GetFileNameWithoutExtension(fullProjectPath)
            : assemblyName.Trim();
        var fullHintBaseDir = Path.GetFullPath(
            string.IsNullOrWhiteSpace(hintBaseDir)
                ? projectDir
                : hintBaseDir);

        var doc = XDocument.Load(fullProjectPath, LoadOptions.None);
        var root = doc.Root ?? throw new InvalidDataException($"Project XML has no root element: '{fullProjectPath}'.");
        var ns = root.Name.Namespace;

        SetOrAddProperty(root, ns, "OutputType", "Library");
        SetOrAddProperty(root, ns, "TargetFramework", TargetFramework);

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

        SaveXmlAtomic(fullProjectPath, doc);

        _logger.LogDebug(
            "Retargeted {Project} ({Assembly}) to {TargetFramework} with {Count} references",
            fullProjectPath, resolvedAssembly, TargetFramework, referencesWritten);

        return new CsprojRetargetResult(fullProjectPath, resolvedAssembly, TargetFramework, referencesWritten);
    }

    internal static void SetOrAddProperty(XElement root, XNamespace ns, string propertyName, string value)
    {
        var existing = root.Descendants()
            .Where(e => string.Equals(e.Name.LocalName, propertyName, StringComparison.OrdinalIgnoreCase))
            .ToList();
        if (existing.Count > 0)
        {
            foreach (var elem in existing)
                elem.Value = value;
            return;
        }

        var propGroup = root.Elements()
            .FirstOrDefault(e => string.Equals(e.Name.LocalName, "PropertyGroup", StringComparison.OrdinalIgnoreCase));
        if (propGroup is null)
        {
            propGroup = new XElement(ns + "PropertyGroup");
            root.AddFirst(propGroup);
        }

        propGroup.Add(new XElement(ns + propertyName, value));
    }

    internal static void CopyWithLangVersion(string sourceCsprojPath, string destCsprojPath, string langVersion)
    {
        var doc = XDocument.Load(sourceCsprojPath, LoadOptions.None);
        var root = doc.Root ?? throw new InvalidDataException($"Project XML has no root element: '{sourceCsprojPath}'.");
        SetOrAddProperty(root, root.Name.Namespace, "LangVersion", langVersion);
        SaveXmlAtomic(destCsprojPath, doc);
    }

    internal static void SaveXmlAtomic(string path, XDocument doc)
    {
        FileOps.WriteAtomic(path, tempPath =>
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
    }

    private void CleanGeneratedSources(string projectDir)
    {
        var propsDir = Path.Combine(projectDir, "Properties");
        if (Directory.Exists(propsDir))
            Directory.Delete(propsDir, recursive: true);

        var removed = 0;
        foreach (var csFile in RoslynReferenceLoader.EnumerateCSharpFiles(projectDir))
        {
            var tree = CSharpSyntaxTree.ParseText(File.ReadAllText(csFile));
            var types = RoslynSymbolHelper.EnumerateTopLevelTypeDeclarations(tree.GetRoot()).ToList();
            if (types.Count == 0)
                continue;

            if (types.All(t => IsGeneratedBoilerplateType(t.Declaration, t.Namespace, t.Name)))
            {
                File.Delete(csFile);
                removed++;
            }
        }

        FileOps.PruneEmptyDirectories(projectDir);
        if (removed > 0)
            _logger.LogDebug("Removed {Count} compiler/Cpp2IL-generated source files from {ProjectDir}", removed, projectDir);
    }

    private static bool IsGeneratedBoilerplateType(MemberDeclarationSyntax decl, string ns, string name)
    {
        if (string.Equals(ns, "Cpp2ILInjected", StringComparison.Ordinal) ||
            ns.StartsWith("Cpp2ILInjected.", StringComparison.Ordinal))
        {
            return true;
        }

        if (string.Equals(name, "UnitySourceGeneratedAssemblyMonoScriptTypes_v1", StringComparison.Ordinal))
            return true;

        if (!TypeNameHelper.IsCompilerGeneratedName(name) &&
            !name.StartsWith("f__AnonymousType", StringComparison.Ordinal) &&
            !string.Equals(name, "PrivateImplementationDetails", StringComparison.Ordinal))
        {
            return false;
        }

        return HasCompilerGeneratedAttribute(decl);
    }

    private static bool HasCompilerGeneratedAttribute(MemberDeclarationSyntax decl)
    {
        foreach (var attrList in decl.AttributeLists)
        {
            foreach (var attr in attrList.Attributes)
            {
                var attrName = attr.Name.ToString();
                if (attrName is "CompilerGenerated" or "CompilerGeneratedAttribute"
                    or "System.Runtime.CompilerServices.CompilerGenerated"
                    or "System.Runtime.CompilerServices.CompilerGeneratedAttribute")
                {
                    return true;
                }
            }
        }

        return false;
    }

    private static bool IsSkippedReference(string stem, string targetAssembly) =>
        string.Equals(stem, targetAssembly, StringComparison.OrdinalIgnoreCase) ||
        string.Equals(stem, "mscorlib", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(stem, "netstandard", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(stem, "System", StringComparison.OrdinalIgnoreCase) ||
        stem.StartsWith("System.", StringComparison.OrdinalIgnoreCase) ||
        stem.StartsWith("Mono.", StringComparison.OrdinalIgnoreCase);
}
