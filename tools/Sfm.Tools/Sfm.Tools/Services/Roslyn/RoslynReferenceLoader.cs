using AsmResolver.DotNet;
using Microsoft.CodeAnalysis;

namespace Sfm.Tools.Services.Roslyn;

internal static class RoslynReferenceLoader
{
    public static MetadataReference LoadPatchedProjectReference(string dllPath)
    {
        var module = ModuleDefinition.FromFile(dllPath);
        if (!DummyDllMetadataPatcher.PatchProjectReference(module))
            return MetadataReference.CreateFromFile(dllPath);

        using var ms = new MemoryStream();
        module.Write(ms);
        return MetadataReference.CreateFromImage(ms.ToArray());
    }

    public static List<MetadataReference> LoadBclAndPatchedReferences(IEnumerable<string> additionalDllPaths)
    {
        var references = new List<MetadataReference>();
        var loadedAssemblyNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var bclPath in ResolveBclReferenceAssemblies())
        {
            var full = Path.GetFullPath(bclPath);
            var asmName = Path.GetFileNameWithoutExtension(full);
            if (loadedAssemblyNames.Add(asmName))
                references.Add(MetadataReference.CreateFromFile(full));
        }

        foreach (var dllPath in additionalDllPaths)
        {
            var full = Path.GetFullPath(dllPath);
            var asmName = Path.GetFileNameWithoutExtension(full);
            if (loadedAssemblyNames.Add(asmName))
                references.Add(LoadPatchedProjectReference(full));
        }

        return references;
    }

    public static IReadOnlyList<string> ResolveBclReferenceAssemblies()
    {
        var preferredTfm = $"net{Environment.Version.Major}.0";
        var runtimeAssemblyDir = Path.GetDirectoryName(typeof(object).Assembly.Location);
        if (!string.IsNullOrEmpty(runtimeAssemblyDir))
        {
            var dotnetRoot = FindDotnetRoot(runtimeAssemblyDir);
            if (dotnetRoot is not null)
            {
                var refPackParent = Path.Combine(dotnetRoot, "packs", "Microsoft.NETCore.App.Ref");
                if (Directory.Exists(refPackParent))
                {
                    var packDirs = Directory.EnumerateDirectories(refPackParent)
                        .OrderByDescending(d => Path.GetFileName(d), StringComparer.Ordinal)
                        .ToList();

                    var preferredDir = packDirs
                        .Select(d => Path.Combine(d, "ref", preferredTfm))
                        .FirstOrDefault(Directory.Exists);

                    var chosenRefDir = preferredDir ?? packDirs
                        .Select(d => Path.Combine(d, "ref"))
                        .Where(Directory.Exists)
                        .SelectMany(Directory.EnumerateDirectories)
                        .OrderByDescending(d => Path.GetFileName(d), StringComparer.Ordinal)
                        .FirstOrDefault();

                    if (chosenRefDir is not null)
                        return Directory.EnumerateFiles(chosenRefDir, "*.dll").OrderBy(p => p, StringComparer.Ordinal).ToList();
                }
            }
        }

        var tpa = AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES") as string;
        if (!string.IsNullOrEmpty(tpa))
        {
            var bclFromTpa = tpa.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries)
                .Where(File.Exists)
                .Where(p =>
                {
                    var name = Path.GetFileName(p);
                    return name.StartsWith("System.", StringComparison.OrdinalIgnoreCase) ||
                           name.Equals("mscorlib.dll", StringComparison.OrdinalIgnoreCase) ||
                           name.Equals("netstandard.dll", StringComparison.OrdinalIgnoreCase);
                })
                .OrderBy(p => p, StringComparer.Ordinal)
                .ToList();
            if (bclFromTpa.Count > 0)
                return bclFromTpa;
        }

        throw new InvalidOperationException("Unable to locate .NET BCL reference assemblies.");
    }

    public static List<string> EnumerateCSharpFiles(string rootDir)
    {
        var files = new List<string>();
        var stack = new Stack<string>();
        stack.Push(rootDir);

        while (stack.Count > 0)
        {
            var current = stack.Pop();
            foreach (var subDir in Directory.EnumerateDirectories(current))
            {
                var name = Path.GetFileName(subDir);
                if (string.Equals(name, "bin", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(name, "obj", StringComparison.OrdinalIgnoreCase) ||
                    name.StartsWith('.'))
                {
                    continue;
                }

                stack.Push(subDir);
            }

            foreach (var file in Directory.EnumerateFiles(current, "*.cs"))
                files.Add(Path.GetFullPath(file));
        }

        files.Sort(StringComparer.Ordinal);
        return files;
    }

    public static string FormatDotFullName(INamedTypeSymbol type)
    {
        var parts = new Stack<string>();
        for (var cur = type; cur is not null; cur = cur.ContainingType)
            parts.Push(cur.Name);
        var joined = string.Join('.', parts);
        var ns = type.ContainingNamespace is { IsGlobalNamespace: false, } cns ? cns.ToDisplayString() : "";
        return string.IsNullOrEmpty(ns) ? joined : $"{ns}.{joined}";
    }

    public static string FormatMetadataFullName(INamedTypeSymbol type)
    {
        if (type.ContainingType is not null)
            return $"{FormatMetadataFullName(type.ContainingType)}+{type.MetadataName}";
        var ns = type.ContainingNamespace is { IsGlobalNamespace: false, } cns ? cns.ToDisplayString() : "";
        return string.IsNullOrEmpty(ns) ? type.MetadataName : $"{ns}.{type.MetadataName}";
    }

    private static string? FindDotnetRoot(string startDir)
    {
        var current = new DirectoryInfo(startDir);
        while (current is not null)
        {
            if (Directory.Exists(Path.Combine(current.FullName, "packs")))
                return current.FullName;
            current = current.Parent;
        }

        return null;
    }
}
