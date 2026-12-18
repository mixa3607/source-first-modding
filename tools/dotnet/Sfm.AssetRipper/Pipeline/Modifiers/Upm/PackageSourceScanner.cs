using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Sfm.AssetRipper.Pipeline.Modifiers.Guids;

namespace Sfm.AssetRipper.Pipeline.Modifiers.Upm;

/// <summary>
/// Scans local UPM package directories (such as <c>Library/PackageCache</c> or
/// <c>Editor/Data/Resources/PackageManager/BuiltInPackages</c>) to index exact
/// <c>.asmdef</c>/<c>.asmref</c> assembly names, <c>.cs.meta</c> GUIDs, and
/// <c>package.json</c> versions.
/// </summary>
internal static class PackageSourceScanner
{
    private static readonly HashSet<string> ExcludedDirectoryNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "Tests",
        "Test",
        "Samples",
        "Documentation",
        "node_modules",
    };

    private static readonly HashSet<string> ClassPrecedingNonDeclTokens = new(StringComparer.Ordinal)
    {
        ":", ",", ".", "where", "new", "typeof", "sizeof", "nameof", "default",
    };

    internal static bool IsExcludedDirectoryName(string name) =>
        name.StartsWith('.') || name.EndsWith('~') || ExcludedDirectoryNames.Contains(name);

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
        var exactFileMatchesByAssembly = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);

        var asmdefRecords = new List<AssemblyScope>();
        var asmdefByName = new Dictionary<string, AssemblyScope>(StringComparer.OrdinalIgnoreCase);
        var asmdefByGuid = new Dictionary<string, AssemblyScope>(StringComparer.OrdinalIgnoreCase);

        foreach (var asmdefPath in EnumeratePackageFiles(pkgDir, ".asmdef"))
        {
            var (asmName, isEditorOrTest) = TryParseAsmdef(asmdefPath);
            var scope = new AssemblyScope(
                Path: asmdefPath,
                Dir: Path.GetDirectoryName(asmdefPath)!,
                AssemblyName: asmName,
                IsEditorOrTest: isEditorOrTest);
            asmdefRecords.Add(scope);

            if (!string.IsNullOrWhiteSpace(asmName))
                asmdefByName.TryAdd(asmName, scope);

            var asmdefGuid = TryReadMetaGuid(asmdefPath + ".meta");
            if (asmdefGuid is not null)
                asmdefByGuid.TryAdd(asmdefGuid, scope);
        }

        var allScopes = new List<AssemblyScope>(asmdefRecords);
        foreach (var asmrefPath in EnumeratePackageFiles(pkgDir, ".asmref"))
        {
            var resolved = TryResolveAsmref(asmrefPath, asmdefByName, asmdefByGuid);
            allScopes.Add(resolved);
        }

        // Deepest assembly definition/reference directory wins.
        allScopes.Sort(static (a, b) =>
        {
            var lenCmp = b.Dir.Length.CompareTo(a.Dir.Length);
            return lenCmp != 0 ? lenCmp : string.CompareOrdinal(a.Path, b.Path);
        });

        var claimedCsFiles = new HashSet<string>(StringComparer.Ordinal);
        foreach (var scope in allScopes)
        {
            var csFiles = EnumeratePackageFiles(scope.Dir, ".cs")
                .OrderBy(static p => p, StringComparer.Ordinal)
                .ToList();

            if (string.IsNullOrWhiteSpace(scope.AssemblyName) || scope.IsEditorOrTest)
            {
                // Still claim files under Editor/Test asmdef/asmref folders so a parent runtime asmdef cannot absorb them.
                foreach (var cs in csFiles)
                    claimedCsFiles.Add(cs);
                continue;
            }

            if (!assemblies.TryGetValue(scope.AssemblyName, out var typeMap))
            {
                typeMap = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                assemblies[scope.AssemblyName] = typeMap;
            }

            if (!exactFileMatchesByAssembly.TryGetValue(scope.AssemblyName, out var exactFileMatches))
            {
                exactFileMatches = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                exactFileMatchesByAssembly[scope.AssemblyName] = exactFileMatches;
            }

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
                    var isExactFileMatch = !typeName.Contains('+') &&
                                           fileStem.Equals(typeName, StringComparison.OrdinalIgnoreCase);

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

            if (allScopes.Any(a => IsUnderDirectory(dllPath, a.Dir)))
                continue;

            var asmName = Path.GetFileNameWithoutExtension(dllPath);
            if (!string.IsNullOrWhiteSpace(asmName) && !IsEditorOrTestAssemblyName(asmName))
                assemblies.TryAdd(asmName, new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase));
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

    private static AssemblyScope TryResolveAsmref(
        string asmrefPath,
        Dictionary<string, AssemblyScope> asmdefByName,
        Dictionary<string, AssemblyScope> asmdefByGuid)
    {
        var dir = Path.GetDirectoryName(asmrefPath)!;
        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(asmrefPath));
            var reference = doc.RootElement.TryGetProperty("reference", out var r) ? r.GetString() : null;
            if (string.IsNullOrWhiteSpace(reference))
                return new AssemblyScope(asmrefPath, dir, null, IsEditorOrTest: true);

            if (reference.StartsWith("GUID:", StringComparison.OrdinalIgnoreCase))
            {
                var hex = reference[5..].Trim();
                if (asmdefByGuid.TryGetValue(hex, out var target))
                    return new AssemblyScope(asmrefPath, dir, target.AssemblyName, target.IsEditorOrTest);

                return new AssemblyScope(asmrefPath, dir, null, IsEditorOrTest: true);
            }

            if (asmdefByName.TryGetValue(reference, out var namedTarget))
                return new AssemblyScope(asmrefPath, dir, namedTarget.AssemblyName, namedTarget.IsEditorOrTest);

            return new AssemblyScope(asmrefPath, dir, reference, IsEditorOrTestAssemblyName(reference));
        }
        catch
        {
            return new AssemblyScope(asmrefPath, dir, null, IsEditorOrTest: true);
        }
    }

    private static bool IsUnderDirectory(string filePath, string dirPath)
    {
        var prefix = dirPath.EndsWith(Path.DirectorySeparatorChar)
            ? dirPath
            : dirPath + Path.DirectorySeparatorChar;
        return filePath.StartsWith(prefix, StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsEditorOrTestAssemblyName(string name) =>
        name.StartsWith("UnityEditor.", StringComparison.OrdinalIgnoreCase) ||
        name.Contains(".Editor", StringComparison.OrdinalIgnoreCase) ||
        name.EndsWith("Editor", StringComparison.OrdinalIgnoreCase) ||
        name.Contains(".Tests", StringComparison.OrdinalIgnoreCase) ||
        name.EndsWith("Tests", StringComparison.OrdinalIgnoreCase);

    private static (string? Name, bool IsEditorOrTest) TryParseAsmdef(string asmdefPath)
    {
        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(asmdefPath));
            var root = doc.RootElement;
            var name = root.TryGetProperty("name", out var n) ? n.GetString() : null;
            if (string.IsNullOrWhiteSpace(name))
                return (null, true);

            if (IsEditorOrTestAssemblyName(name))
                return (name, true);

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
                if (GuidHex.IsValid(hex))
                    return hex.ToString().ToLowerInvariant();
            }

            if (lineNo >= 6)
                break;
        }

        return null;
    }

    /// <summary>
    /// Extracts declared class names with full nested namespace and <c>Outer+Inner</c>
    /// type qualifiers using a brace-aware C# lexer that skips comments, string/char literals,
    /// and preprocessor directive lines (while still scanning code inside <c>#if</c> branches).
    /// </summary>
    internal static IEnumerable<(string Namespace, string TypeName)> ExtractDeclaredTypes(string csPath)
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

        var tokens = TokenizeCSharp(text);
        var seen = new HashSet<(string, string)>();
        var fileScopedNamespace = string.Empty;
        var scopes = new Stack<LexScope>();
        var braceDepth = 0;

        string? pendingScopeName = null;
        var pendingIsNamespace = false;
        var pendingIsType = false;

        for (var i = 0; i < tokens.Count; i++)
        {
            var tok = tokens[i];
            if (tok == "{")
            {
                braceDepth++;
                if (pendingScopeName is not null)
                {
                    scopes.Push(new LexScope(pendingScopeName, pendingIsNamespace, braceDepth));
                    pendingScopeName = null;
                    pendingIsNamespace = false;
                    pendingIsType = false;
                }

                continue;
            }

            if (tok == "}")
            {
                while (scopes.Count > 0 && scopes.Peek().BraceDepth >= braceDepth)
                    scopes.Pop();
                if (braceDepth > 0)
                    braceDepth--;
                pendingScopeName = null;
                pendingIsNamespace = false;
                pendingIsType = false;
                continue;
            }

            if (tok == ";")
            {
                if (pendingIsNamespace && pendingScopeName is not null)
                    fileScopedNamespace = pendingScopeName;
                pendingScopeName = null;
                pendingIsNamespace = false;
                pendingIsType = false;
                continue;
            }

            if (tok == "namespace" && i + 1 < tokens.Count && IsIdentifier(tokens[i + 1]))
            {
                var nsBuilder = new StringBuilder(tokens[++i]);
                while (i + 2 < tokens.Count && tokens[i + 1] == "." && IsIdentifier(tokens[i + 2]))
                {
                    nsBuilder.Append('.');
                    nsBuilder.Append(tokens[i + 2]);
                    i += 2;
                }

                pendingScopeName = nsBuilder.ToString();
                pendingIsNamespace = true;
                pendingIsType = false;
                continue;
            }

            if (tok == "class" && i + 1 < tokens.Count && IsIdentifier(tokens[i + 1]))
            {
                var prev = i > 0 ? tokens[i - 1] : string.Empty;
                if (ClassPrecedingNonDeclTokens.Contains(prev))
                    continue;

                var name = tokens[++i];
                if (name == "where")
                    continue;

                var fullNs = BuildFullNamespace(fileScopedNamespace, scopes);
                var fullType = BuildFullTypeName(scopes, name);
                if (seen.Add((fullNs, fullType)))
                    yield return (fullNs, fullType);

                pendingScopeName = name;
                pendingIsNamespace = false;
                pendingIsType = true;
                continue;
            }

            if ((tok is "struct" or "record") && i + 1 < tokens.Count && IsIdentifier(tokens[i + 1]))
            {
                var prev = i > 0 ? tokens[i - 1] : string.Empty;
                if (ClassPrecedingNonDeclTokens.Contains(prev))
                    continue;

                var next = tokens[++i];
                if (tok == "record" && next is "class" or "struct" && i + 1 < tokens.Count && IsIdentifier(tokens[i + 1]))
                    next = tokens[++i];

                // Track enclosing struct/record scopes so classes nested inside structs get Outer+Inner qualifiers.
                pendingScopeName = next;
                pendingIsNamespace = false;
                pendingIsType = true;
                continue;
            }

            // Do not accidentally attach a pending type/namespace scope to an unrelated body after an attribute/expression.
            if (pendingIsType && tok == "=")
            {
                pendingScopeName = null;
                pendingIsType = false;
            }
        }
    }

    private static string BuildFullNamespace(string fileScopedNamespace, Stack<LexScope> scopes)
    {
        List<string>? parts = null;
        if (!string.IsNullOrEmpty(fileScopedNamespace))
            parts = [fileScopedNamespace];

        foreach (var scope in scopes.Reverse())
        {
            if (!scope.IsNamespace)
                continue;

            parts ??= [];
            parts.Add(scope.Name);
        }

        return parts is null ? string.Empty : string.Join('.', parts);
    }

    private static string BuildFullTypeName(Stack<LexScope> scopes, string leafName)
    {
        List<string>? parts = null;
        foreach (var scope in scopes.Reverse())
        {
            if (scope.IsNamespace)
                continue;

            parts ??= [];
            parts.Add(scope.Name);
        }

        if (parts is null)
            return leafName;

        parts.Add(leafName);
        return string.Join('+', parts);
    }

    private static bool IsIdentifier(string token) =>
        token.Length > 0 && (char.IsLetter(token[0]) || token[0] == '_');

    private static List<string> TokenizeCSharp(string text)
    {
        var tokens = new List<string>(256);
        var len = text.Length;
        var i = 0;
        var atLineStart = true;

        while (i < len)
        {
            var ch = text[i];

            if (ch is '\r' or '\n')
            {
                atLineStart = true;
                i++;
                continue;
            }

            if (char.IsWhiteSpace(ch))
            {
                i++;
                continue;
            }

            // Skip preprocessor directive lines (#if, #else, #region, etc.) while keeping code inside branches.
            if (atLineStart && ch == '#')
            {
                while (i < len && text[i] is not ('\r' or '\n'))
                    i++;
                continue;
            }

            atLineStart = false;

            // Line comment.
            if (ch == '/' && i + 1 < len && text[i + 1] == '/')
            {
                i += 2;
                while (i < len && text[i] is not ('\r' or '\n'))
                    i++;
                continue;
            }

            // Block comment.
            if (ch == '/' && i + 1 < len && text[i + 1] == '*')
            {
                i += 2;
                while (i + 1 < len && !(text[i] == '*' && text[i + 1] == '/'))
                    i++;
                i = Math.Min(len, i + 2);
                continue;
            }

            // Raw string literal ("""...""").
            if (ch == '"' && i + 2 < len && text[i + 1] == '"' && text[i + 2] == '"')
            {
                var quoteCount = 0;
                while (i < len && text[i] == '"')
                {
                    quoteCount++;
                    i++;
                }

                while (i < len)
                {
                    if (text[i] == '"')
                    {
                        var run = 0;
                        while (i < len && text[i] == '"')
                        {
                            run++;
                            i++;
                        }

                        if (run >= quoteCount)
                            break;
                    }
                    else
                    {
                        i++;
                    }
                }

                continue;
            }

            // Verbatim string literal (@"..." or $@"..." or @$"...").
            if ((ch == '@' && i + 1 < len && text[i + 1] == '"') ||
                (ch == '$' && i + 2 < len && text[i + 1] == '@' && text[i + 2] == '"') ||
                (ch == '@' && i + 2 < len && text[i + 1] == '$' && text[i + 2] == '"'))
            {
                while (i < len && text[i] != '"')
                    i++;
                i++; // skip opening quote
                while (i < len)
                {
                    if (text[i] == '"')
                    {
                        if (i + 1 < len && text[i + 1] == '"')
                        {
                            i += 2;
                            continue;
                        }

                        i++;
                        break;
                    }

                    i++;
                }

                continue;
            }

            // Regular or interpolated string literal ("..." or $"...").
            if (ch == '"' || (ch == '$' && i + 1 < len && text[i + 1] == '"'))
            {
                if (ch == '$')
                    i++;
                i++; // skip opening quote
                while (i < len && text[i] is not ('\r' or '\n'))
                {
                    if (text[i] == '\\')
                    {
                        i += 2;
                        continue;
                    }

                    if (text[i] == '"')
                    {
                        i++;
                        break;
                    }

                    i++;
                }

                continue;
            }

            // Character literal ('a', '\'', '"').
            if (ch == '\'')
            {
                i++;
                while (i < len && text[i] is not ('\r' or '\n'))
                {
                    if (text[i] == '\\')
                    {
                        i += 2;
                        continue;
                    }

                    if (text[i] == '\'')
                    {
                        i++;
                        break;
                    }

                    i++;
                }

                continue;
            }

            // Identifier (or @verbatimIdentifier).
            if (char.IsLetter(ch) || ch == '_' || (ch == '@' && i + 1 < len && (char.IsLetter(text[i + 1]) || text[i + 1] == '_')))
            {
                if (ch == '@')
                    i++;
                var start = i;
                while (i < len && (char.IsLetterOrDigit(text[i]) || text[i] == '_'))
                    i++;
                tokens.Add(text[start..i]);
                continue;
            }

            // Single-character punctuation relevant to declaration/scope tracking.
            if (ch is '{' or '}' or ';' or ':' or ',' or '.' or '=')
                tokens.Add(ch.ToString());

            i++;
        }

        return tokens;
    }

    private readonly record struct AssemblyScope(
        string Path,
        string Dir,
        string? AssemblyName,
        bool IsEditorOrTest);

    private readonly record struct LexScope(
        string Name,
        bool IsNamespace,
        int BraceDepth);
}
