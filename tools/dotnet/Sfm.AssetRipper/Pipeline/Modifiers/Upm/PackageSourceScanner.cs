using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging;

namespace Sfm.AssetRipper.Pipeline.Modifiers.Upm;

/// <summary>
/// Scans local UPM package directories (such as <c>Library/PackageCache</c> or
/// <c>Editor/Data/Resources/PackageManager/BuiltInPackages</c>) to index exact
/// <c>.asmdef</c> assembly names, <c>.cs.meta</c> GUIDs, and <c>package.json</c> versions.
/// </summary>
internal static partial class PackageSourceScanner
{
    public static List<UpmCatalog.CatalogPackage> ScanDirectories(
        IReadOnlyList<string> sourceDirs,
        ILogger logger)
    {
        var packages = new List<UpmCatalog.CatalogPackage>();
        foreach (var dir in sourceDirs)
        {
            if (!Directory.Exists(dir))
            {
                logger.LogWarning("Package source directory does not exist: {Path}", dir);
                continue;
            }

            var foundInDir = 0;
            foreach (var packageJsonPath in FindPackageJsonFiles(dir))
            {
                var pkg = TryScanPackage(packageJsonPath);
                if (pkg is not null)
                {
                    packages.Add(pkg);
                    foundInDir++;
                }
            }

            logger.LogInformation("Scanned {Count} UPM package(s) from {Path}", foundInDir, dir);
        }

        return packages;
    }

    private static IEnumerable<string> FindPackageJsonFiles(string rootDir)
    {
        var stack = new Stack<string>();
        stack.Push(rootDir);

        while (stack.Count > 0)
        {
            var current = stack.Pop();
            var pkgJson = Path.Combine(current, "package.json");
            if (File.Exists(pkgJson))
            {
                yield return pkgJson;
                continue;
            }

            foreach (var subDir in Directory.EnumerateDirectories(current))
            {
                var name = Path.GetFileName(subDir);
                if (name.StartsWith('.') || name.EndsWith('~') ||
                    name.Equals("node_modules", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                stack.Push(subDir);
            }
        }
    }

    private static readonly HashSet<string> ExcludedDirectoryNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "Tests",
        "Test",
        "Samples",
        "Documentation",
        "node_modules",
    };

    private static bool IsExcludedDirectoryName(string name) =>
        name.StartsWith('.') || name.EndsWith('~') || ExcludedDirectoryNames.Contains(name);

    private static IEnumerable<string> EnumeratePackageFiles(string rootDir, string extension)
    {
        var stack = new Stack<string>();
        stack.Push(rootDir);

        while (stack.Count > 0)
        {
            var current = stack.Pop();
            foreach (var file in Directory.EnumerateFiles(current))
            {
                if (file.EndsWith(extension, StringComparison.OrdinalIgnoreCase))
                    yield return file;
            }

            foreach (var subDir in Directory.EnumerateDirectories(current))
            {
                if (!IsExcludedDirectoryName(Path.GetFileName(subDir)))
                    stack.Push(subDir);
            }
        }
    }

    internal static UpmCatalog.CatalogPackage? TryScanPackage(string packageJsonPath, bool fromPackageSource = true)
    {
        string? pkgName;
        string? pkgVersion;
        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(packageJsonPath));
            var root = doc.RootElement;
            pkgName = root.TryGetProperty("name", out var n) ? n.GetString() : null;
            pkgVersion = root.TryGetProperty("version", out var v) ? v.GetString() : null;
        }
        catch
        {
            return null;
        }

        if (string.IsNullOrWhiteSpace(pkgName) || string.IsNullOrWhiteSpace(pkgVersion))
            return null;

        var pkgDir = Path.GetDirectoryName(packageJsonPath)!;
        var assemblies = new Dictionary<string, Dictionary<string, string>>(StringComparer.OrdinalIgnoreCase);

        // Index runtime .asmdef files and their .cs + .cs.meta siblings.
        var asmdefs = EnumeratePackageFiles(pkgDir, ".asmdef")
            .Select(static p => (Path: p, Dir: Path.GetDirectoryName(p)!))
            .OrderByDescending(static x => x.Dir.Length)
            .ThenBy(static x => x.Path, StringComparer.Ordinal)
            .ToList();

        var claimedCsFiles = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (asmdefPath, asmdefDir) in asmdefs)
        {
            var (asmName, isEditorOrTest) = TryParseAsmdef(asmdefPath);
            var csFiles = EnumeratePackageFiles(asmdefDir, ".cs")
                .OrderBy(static p => p, StringComparer.Ordinal)
                .ToList();

            if (string.IsNullOrWhiteSpace(asmName) || isEditorOrTest)
            {
                // Still claim files under Editor/Test asmdef folders so a parent runtime asmdef doesn't absorb them.
                foreach (var cs in csFiles)
                    claimedCsFiles.Add(cs);
                continue;
            }

            if (!assemblies.TryGetValue(asmName, out var typeMap))
            {
                typeMap = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                assemblies[asmName] = typeMap;
            }

            var exactFileMatches = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var csPath in csFiles)
            {
                if (!claimedCsFiles.Add(csPath))
                    continue;

                var guid = TryReadMetaGuid(csPath + ".meta");
                if (guid is null)
                    continue;

                var fileStem = Path.GetFileNameWithoutExtension(csPath);
                foreach (var (ns, typeName) in ExtractDeclaredTypes(csPath))
                {
                    var key = UpmCatalog.MakeTypeKey(ns, typeName);
                    var isExactFileMatch = fileStem.Equals(typeName, StringComparison.OrdinalIgnoreCase);

                    // Unity binds a partial MonoBehaviour/ScriptableObject to the .cs file matching its class name.
                    if (isExactFileMatch)
                    {
                        typeMap[key] = guid;
                        exactFileMatches.Add(key);
                    }
                    else if (!exactFileMatches.Contains(key))
                    {
                        typeMap.TryAdd(key, guid);
                    }
                }
            }
        }

        // Also register precompiled runtime DLLs bundled inside the UPM package (e.g. Newtonsoft.Json.dll).
        foreach (var dllPath in EnumeratePackageFiles(pkgDir, ".dll").OrderBy(static p => p, StringComparer.Ordinal))
        {
            if (dllPath.Contains($"{Path.DirectorySeparatorChar}Editor{Path.DirectorySeparatorChar}", StringComparison.OrdinalIgnoreCase))
                continue;

            if (!File.Exists(dllPath + ".meta"))
                continue;

            if (asmdefs.Any(a => IsUnderDirectory(dllPath, a.Dir)))
                continue;

            var asmName = Path.GetFileNameWithoutExtension(dllPath);
            if (!string.IsNullOrWhiteSpace(asmName) &&
                !asmName.EndsWith(".Editor", StringComparison.OrdinalIgnoreCase) &&
                !asmName.EndsWith("Editor", StringComparison.OrdinalIgnoreCase))
            {
                assemblies.TryAdd(asmName, new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase));
            }
        }

        if (assemblies.Count == 0)
            return null;

        return new UpmCatalog.CatalogPackage
        {
            Name = pkgName,
            Version = pkgVersion,
            Assemblies = assemblies,
            FromPackageSource = fromPackageSource,
        };
    }

    private static bool IsUnderDirectory(string filePath, string dirPath)
    {
        var prefix = dirPath.EndsWith(Path.DirectorySeparatorChar)
            ? dirPath
            : dirPath + Path.DirectorySeparatorChar;
        return filePath.StartsWith(prefix, StringComparison.OrdinalIgnoreCase);
    }

    private static (string? Name, bool IsEditorOrTest) TryParseAsmdef(string asmdefPath)
    {
        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(asmdefPath));
            var root = doc.RootElement;
            var name = root.TryGetProperty("name", out var n) ? n.GetString() : null;
            if (string.IsNullOrWhiteSpace(name))
                return (null, true);

            if (name.StartsWith("UnityEditor.", StringComparison.OrdinalIgnoreCase) ||
                name.Contains(".Editor", StringComparison.OrdinalIgnoreCase) ||
                name.EndsWith("Editor", StringComparison.OrdinalIgnoreCase) ||
                name.Contains(".Tests", StringComparison.OrdinalIgnoreCase) ||
                name.EndsWith("Tests", StringComparison.OrdinalIgnoreCase))
            {
                return (name, true);
            }

            if (root.TryGetProperty("includePlatforms", out var platforms) &&
                platforms.ValueKind == JsonValueKind.Array &&
                platforms.GetArrayLength() == 1 &&
                string.Equals(platforms[0].GetString(), "Editor", StringComparison.OrdinalIgnoreCase))
            {
                return (name, true);
            }

            return (name, false);
        }
        catch
        {
            return (null, true);
        }
    }

    private static string? TryReadMetaGuid(string metaPath)
    {
        if (!File.Exists(metaPath))
            return null;

        var lineNo = 0;
        foreach (var rawLine in File.ReadLines(metaPath))
        {
            lineNo++;
            var line = rawLine.AsSpan();
            if (line.StartsWith("guid:", StringComparison.Ordinal))
            {
                var hex = line["guid:".Length..].Trim();
                if (hex.Length == 32)
                    return hex.ToString().ToLowerInvariant();
            }

            if (lineNo >= 6)
                break;
        }

        return null;
    }

    private static IEnumerable<(string Namespace, string TypeName)> ExtractDeclaredTypes(string csPath)
    {
        string text;
        try
        {
            text = File.ReadAllText(csPath);
        }
        catch
        {
            yield break;
        }

        // Strip comments and string literals so commented-out or codegen-embedded declarations don't match.
        var cleaned = CommentsAndStringsRegex().Replace(text, " ");

        var currentNs = string.Empty;
        var fileScopedNs = FileScopedNamespaceRegex().Match(cleaned);
        if (fileScopedNs.Success)
            currentNs = fileScopedNs.Groups[1].Value;

        var nsMatches = BlockNamespaceRegex().Matches(cleaned);
        var nsRanges = new List<(int Index, string Name)>(nsMatches.Count);
        foreach (Match m in nsMatches)
            nsRanges.Add((m.Index, m.Groups[1].Value));

        var seen = new HashSet<(string, string)>();
        foreach (Match m in TypeDeclRegex().Matches(cleaned))
        {
            var typeName = m.Groups[1].Value;
            if (typeName.Equals("where", StringComparison.Ordinal))
                continue;

            var ns = currentNs;
            if (nsRanges.Count > 0)
            {
                for (var i = nsRanges.Count - 1; i >= 0; i--)
                {
                    if (nsRanges[i].Index < m.Index)
                    {
                        ns = nsRanges[i].Name;
                        break;
                    }
                }
            }

            if (seen.Add((ns, typeName)))
                yield return (ns, typeName);
        }
    }

    [GeneratedRegex(@"/\*[\s\S]*?\*/|//[^\r\n]*|@""(?:""""|[^""])*""|""(?:\\.|[^""\\\r\n])*""")]
    private static partial Regex CommentsAndStringsRegex();

    [GeneratedRegex(@"(?m)^\s*namespace\s+([A-Za-z_][A-Za-z0-9_.]*)\s*;")]
    private static partial Regex FileScopedNamespaceRegex();

    [GeneratedRegex(@"(?m)^\s*namespace\s+([A-Za-z_][A-Za-z0-9_.]*)\s*\{")]
    private static partial Regex BlockNamespaceRegex();

    [GeneratedRegex(@"(?<!:\s*)\bclass\s+([A-Za-z_][A-Za-z0-9_]*)")]
    private static partial Regex TypeDeclRegex();
}
